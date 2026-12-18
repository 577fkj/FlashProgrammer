"""Check reviewed catalog data and the per-entry review inventory."""
import json
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]


class DatasheetReviewChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.catalog = json.loads((ROOT / "chips.json").read_text(encoding="utf-8"))
        cls.chips = {chip["model"]: chip for chip in cls.catalog["chips"]}
        cls.review = json.loads((ROOT / "datasheets/review.json").read_text(encoding="utf-8"))
        cls.reviews = {record["model"]: record for record in cls.review["chips"]}

    def test_review_inventory_and_merged_entries(self):
        def check_pages(pages, count):
            if type(pages) is int:
                self.assertGreaterEqual(pages, 1)
                self.assertLessEqual(pages, count)
                return {pages}
            self.assertIsInstance(pages, (list, dict))
            numbers = set()
            for page in pages.values() if isinstance(pages, dict) else pages:
                numbers.update(check_pages(page, count))
            return numbers

        def check_references(value, allowed, references):
            if isinstance(value, list):
                for item in value:
                    check_references(item, allowed, references)
            if not isinstance(value, dict):
                return
            ref = value.get("document", value.get("path"))
            if isinstance(ref, dict):
                ref = ref.get("path")
            if isinstance(ref, str):
                self.assertIn(ref, references)
                allowed = references[ref]
            for key, child in value.items():
                # Scalar blockErasePages and writeCachePages count memory pages, not PDF pages.
                if key in ("page", "pdfPage", "pages") or (
                        key.endswith("Pages") and key != "pdfToPrintedPages" and isinstance(child, (list, dict))):
                    numbers = check_pages(child, max(allowed, default=0))
                    self.assertTrue(numbers, key)
                    self.assertLessEqual(numbers, allowed, (key, ref, numbers - allowed))
                else:
                    check_references(child, allowed, references)

        chips = self.catalog["chips"]
        records = self.review["chips"]
        self.assertEqual([record["key"] for record in records], [chip["key"] for chip in chips])
        self.assertEqual(self.review["catalogEntryCount"], len(chips))
        self.assertEqual(len({(chip["bus"], chip["model"].strip().upper()) for chip in chips}), len(chips))
        keys = {chip["key"] for chip in chips}
        merged = self.review["mergedEntries"]
        self.assertEqual(len({entry["key"] for entry in merged}), len(merged))
        self.assertEqual(self.review["originalEntryCount"], len(chips) + len(merged))
        for entry in merged:
            with self.subTest(key=entry["key"]):
                self.assertNotIn(entry["key"], keys)
                self.assertIn(entry["retainedKey"], keys)
        for chip, record in zip(chips, records):
            with self.subTest(key=chip["key"]):
                self.assertEqual(record["model"], chip["model"])
                self.assertIn(record["status"], ("pending", "fields-reviewed", "reviewed"))
                if record["status"] != "pending":
                    self.assertTrue(record["reviewedFields"])
                    self.assertIsInstance(record["remainingFields"], list)
                    self.assertEqual(bool(record["remainingFields"]), record["status"] == "fields-reviewed")
                    self.assertTrue(record["documents"])
                    self.assertTrue(record["verifiedValues"])
                else:
                    self.assertFalse(record.get("verifiedValues"))
                cited_pages = set()
                references = {}
                for document in record.get("documents", []):
                    path = (ROOT / document["path"]).resolve()
                    self.assertTrue(path.is_relative_to(ROOT / "datasheets"))
                    self.assertTrue(path.is_file())
                    self.assertTrue(document["url"].startswith(("http://", "https://")))
                    self.assertGreater(document["pageCount"], 0)
                    self.assertTrue(document["pages"])
                    pages = check_pages(document["pages"], document["pageCount"])
                    self.assertTrue(any(document.get(field) for field in
                                        ("version", "revision", "orderNumber", "publicationDate")))
                    if "versionPages" in document:
                        pages.update(check_pages(document["versionPages"], document["pageCount"]))
                    cited_pages.update(pages)
                    references[document["path"]] = pages
                    if document.get("id"):
                        self.assertNotIn(document["id"], references)
                        references[document["id"]] = pages
                    if record["status"] != "pending":
                        self.assertIn(document["url"], [s["location"] for s in chip["source"] if s["kind"] == "datasheet"])
                for field, value in record.items():
                    if field not in ("documents", "sourceAttempts"):
                        check_references(value, cited_pages, references)

    def test_programming_profiles_fit_reviewed_device_limits(self):
        for chip, record in zip(self.catalog["chips"], self.review["chips"]):
            if not (profile := chip.get("profile")):
                continue
            with self.subTest(key=chip["key"]):
                self.assertEqual(record["status"], "reviewed")
                facts, values = record["protocolFacts"], record["verifiedValues"]
                parameters = values[f"protocolProfiles.{profile}.parameters"]
                self.assertEqual(parameters.get("value", parameters),
                                 self.catalog["protocolProfiles"][profile]["parameters"])
                self.assertLessEqual(chip["clockHz"], facts["maxClockHz"])
                self.assertEqual(set(chip["timeoutsMs"]) - {"transfer"}, set(facts["maxTimeUs"]))
                for operation, limit in facts["maxTimeUs"].items():
                    self.assertGreaterEqual(chip["timeoutsMs"][operation] * 1000, limit)
                erase = chip["geometry"]["eraseTypes"]
                self.assertEqual(len(erase), len(facts["erase"]))
                for actual, limit in zip(erase, facts["erase"]):
                    self.assertEqual((actual["opcode"], actual["sizeBytes"]),
                                     (limit["opcode"], limit["sizeBytes"]))
                    self.assertGreaterEqual(actual["timeoutMs"], limit["maxTimeMs"])

    def test_revised_factory_markers_and_dataflash_identification(self):
        model = "W25N01GVZEIG"
        marks = self.chips[model]["nand"]["badBlocks"]
        self.assertEqual(marks["scanPages"], [0])
        self.assertEqual(marks["markers"], [dict(area="main", offset=0, length=1),
                                            dict(area="oob", offset=0, length=2)])
        self.assertEqual(self.reviews[model]["verifiedValues"]["nand.badBlocks.markers"]["value"],
                         marks["markers"])
        for suffix in ("", "_page512", "_page528"):
            model = "AT45DB321D" + suffix
            read = self.reviews[model]["verifiedValues"]["readId.transaction"]["value"]
            self.assertEqual(read, dict(opcode="9F", addressBytes=0, dummyBytes=0, responseHex="1F270100"))
            self.assertEqual(self.chips[model]["idMatch"], [dict(value="1F2701", mask="FFFFFF")])
        self.assertEqual(self.chips["AT45D041"]["idMatch"], [])
        self.assertEqual(self.reviews["AT45D041"]["verifiedValues"]["dataflashStatusReadCommand"], "57")

    def test_avr_isp_matches_controller_and_host_limits(self):
        for chip, record in zip(self.catalog["chips"], self.review["chips"]):
            if chip["bus"] != "AVR" or record["status"] == "pending":
                continue
            with self.subTest(model=chip["model"]):
                definition = record.get("deviceDefinition")
                if definition:
                    self.assertEqual(definition["model"], chip["model"])
                    self.assertEqual(definition["signature"], chip["idMatch"][0]["value"])
                    self.assertIn(definition["url"], [s["location"] for s in chip["source"] if s["kind"] == "import-xml"])
                facts = record.get("protocolFacts", {})
                if record["status"] == "reviewed":
                    self.assertEqual(chip["idMatch"], [{"value": record["verifiedValues"]["signature"], "mask": "FFFFFF"}])
                    self.assertEqual(facts["catalogWriteUnitBytes"], chip["geometry"]["pageBytes"])
                    if facts.get("selectionOnly"):
                        self.assertNotIn("avr", chip.get("features", {}))
                        self.assertNotIn("ISP", facts["programmingInterfaces"])
                        continue
                    self.assertEqual(facts["isp"]["echo"], "53")
                if "isp" not in facts:
                    continue
                avr = chip["features"]["avr"]
                isp, host = facts["isp"], facts["host"]
                self.assertEqual((isp["enable"], isp["readSignature"], isp["readEeprom"], isp["writeEeprom"]),
                                 ("AC53", "3000", "A0", "C0"))
                self.assertEqual(host["clockHz"], avr["clockHz"])
                self.assertGreaterEqual(host["settleMs"], isp["settleMs"])
                self.assertEqual(host["eepromWriteDelayMs"], avr.get("eepromWriteDelayMs", 10))
                self.assertGreaterEqual(host["eepromWriteDelayMs"], isp["eepromWaitMs"])
                self.assertEqual(set(isp["readRegister"]), {r["name"] for r in avr["registers"]})
                self.assertEqual(set(isp["writeRegister"]), {r["name"] for r in avr["registers"] if r["writable"]})
                if isp["writeRegister"]:
                    self.assertGreaterEqual(host["fuseWriteDelayMs"], isp.get("fuseWaitMs", 0))
                for feature in record["controllerFeatureFacts"]:
                    values = feature["verifiedFields"]
                    for field in ("eepromBytes", "eepromPageBytes"):
                        self.assertEqual(avr[field], values[field])
                    if record["status"] == "reviewed":
                        for reg in avr["registers"]:
                            bits = values.get("registerLayouts", {}).get(reg["name"])
                            if bits is None and reg["name"] == "lock":
                                bits = feature.get("serialReadLockBits", feature.get("serialReadLockFuseBits"))
                            self.assertEqual(reg["bits"], bits)

    def test_avr_exact_revisions_and_extended_fuse_write_scope(self):
        chip, record = self.chips["ATmega162"], self.reviews["ATmega162"]
        ext = next(register for register in chip["features"]["avr"]["registers"] if register["name"] == "ext")
        self.assertFalse(ext["writable"])
        self.assertEqual(ext["bits"], ["", "BODLEVEL0", "BODLEVEL1", "BODLEVEL2", "M161C", "", "", ""])
        self.assertNotIn("ext", record["protocolFacts"]["isp"]["writeRegister"])
        self.assertEqual(record["protocolFacts"]["isp"]["readRegister"]["ext"], "5008")
        table = record["protocolFacts"]["extendedFuseSpecification"]
        self.assertEqual(table["inputByte4AsPrinted"], "xxxx xxii")
        self.assertEqual(table["layoutBits"], [1, 2, 3, 4])
        self.assertFalse(table["hostWritable"])
        self.assertIn("2513L-AVR-03/2013", [document["version"] for document in record["documents"]])
        self.assertEqual(record["status"], "fields-reviewed")
        tiny = self.reviews["ATtiny15"]
        self.assertEqual(tiny["candidateModelFacts"]["ATtiny15L"]["facts"]["physicalModel"]["value"], "ATtiny15L")
        self.assertEqual(tiny["status"], "fields-reviewed")
        self.assertEqual(self.chips["ATtiny15"]["model"], "ATtiny15")
        self.assertNotIn("ATtiny15L", tiny["reviewedFields"])

    def test_reviewed_serial_selections_match_device_and_host_settings(self):
        for chip, record in zip(self.catalog["chips"], self.review["chips"]):
            if record["status"] != "reviewed" or chip.get("profile"):
                continue
            with self.subTest(key=chip["key"]):
                values = record["verifiedValues"]
                self.assertEqual(values["manufacturer"], chip["manufacturer"])
                for field, expected in (("bus", chip["bus"]),
                                        ("geometry.capacityBytes", chip["geometry"]["capacityBytes"]),
                                        ("geometry.pageBytes", chip["geometry"]["pageBytes"])):
                    value = values[field]
                    self.assertEqual(value["value"] if isinstance(value, dict) else value, expected)
                self.assertTrue({"manufacturer", "bus", "geometry.capacityBytes", "geometry.pageBytes",
                                 "protocolFacts"}.issubset(record["reviewedFields"]))
                self.assertEqual(record["selectionSettings"], dict(clockHz=chip["clockHz"],
                                 supplyMv=chip["voltageMv"]["selected"], idMatch=chip["idMatch"]))
                facts = record["protocolFacts"]
                if chip["bus"] == "I2C_EEPROM":
                    self.assertEqual(1 << (facts["wordAddressBits"] + facts["bankAddressBits"] +
                                          facts.get("controlByteAddressBits", 0)),
                                     chip["geometry"]["capacityBytes"])
                    self.assertLessEqual(facts["wordAddressBits"], 8 * facts["wordAddressBytes"])
                    self.assertGreaterEqual(facts["maxClockHz"], chip["clockHz"])
                if chip["bus"] == "MICROWIRE":
                    self.assertTrue(values["acLimitsByDocument"])
                    page = chip["geometry"]["pageBytes"]
                    if page:
                        words = facts.get("pageWriteWords", 1)
                        self.assertEqual(facts["organizationBits"] * words, page * 8)
                    if facts.get("frameFormat") in ("address-command-data", "address-mode-data"):
                        self.assertEqual(facts["addressBits"], 8)
                        self.assertEqual(page << facts["significantAddressBits"], chip["geometry"]["capacityBytes"])
                        self.assertEqual(facts["programClocks"], 16 + page * 8)
                        self.assertEqual(facts["csActiveLevel"], 0)
                        if facts["frameFormat"] == "address-command-data":
                            self.assertEqual(chip["manufacturer"], "TOSHIBA")
                            self.assertEqual(facts["writeEnableClocks"], 16)
                            self.assertEqual(facts["commandBitsInTransmissionOrder"]["enable"], "10010000")
                            self.assertEqual(facts["dataOrder"], "D0 first")
                        else:
                            self.assertEqual(chip["manufacturer"], "SONY")
                            self.assertNotIn("writeEnableClocks", facts)
                            self.assertEqual(facts["modeBitsInTransmissionOrder"]["write"], "0010")
                            self.assertEqual(facts["dataOrder"], "D7 first")
                        continue
                    if facts.get("frameFormat") == "M6M800":
                        self.assertEqual(chip["manufacturer"], "MITSUBISHI")
                        self.assertEqual(facts["unusedTrailingAddressBits"], "0" * (8 - facts["significantAddressBits"]))
                        self.assertEqual(facts["powerUpWriteState"], "undefined")
                        self.assertTrue(facts["writeEnableRequired"])
                        self.assertEqual(facts["modeBits"]["enable"], "10100011")
                        self.assertEqual(facts["dataOrder"], "D0 through D7, then D8 through D15")
                    elif chip["model"].split("_")[0] in ("NMC9306", "NMC9307", "ER5911", "ER5912", "CAT35C204", "BR93C46"):
                        self.assertNotIn("powerUpWritesDisabled", facts)
                        self.assertEqual(facts["powerUpWriteState"], "not specified")
                        self.assertTrue(facts["writeEnableRequired"])
                    else:
                        self.assertTrue(facts["powerUpWritesDisabled"])
                    if facts.get("frameFormat") in ("AK64", "BR90", "M6M800"):
                        self.assertEqual(facts["csActiveLevel"], 0)
                        self.assertEqual(facts["headerClockCycles"], 16)
                        self.assertEqual(facts["programClocks"], 32)
                        self.assertEqual(facts["writeEnableClocks"], 16)
                        self.assertEqual(facts["writeDisableClocks"], 16)
                        self.assertEqual(page << facts["significantAddressBits"], chip["geometry"]["capacityBytes"])
                        if facts["frameFormat"] != "M6M800":
                            self.assertEqual(facts["dataOrder"], "D15 first" if facts["frameFormat"] == "AK64" else "D0 first")
                        self.assertNotIn("profile", chip)
                        continue
                    if page:
                        self.assertEqual(facts["writeEnableClocks"],
                                         1 + facts.get("opcodeBits", 2) + facts["addressBits"])
                    else:
                        self.assertEqual(values["writeUnitBytesByWordBits"], {"8": 1, "16": 2})
                        self.assertEqual(set(facts["writeAddressBitsByOrganization"]), {"8", "16"})
                if chip["bus"] == "SPI_EEPROM":
                    self.assertEqual(chip["statusRegisters"]["source"], "Datasheet")
                    self.assertGreater(facts["maxWriteCycleMs"], 0)
                    self.assertGreaterEqual(facts["maxClockHz"], chip["clockHz"])

    def test_microchip_eeprom_block_select_and_write_protection(self):
        for model, select, boundary in (("24LC515", "B0 A1 A0", 32768),
                                        ("24LC1025", "B0 A1 A0", 65536),
                                        ("24LC1026", "A2 A1 B0", 65536)):
            for name in (model, "_" + model):
                with self.subTest(model=name):
                    record = self.reviews[name]
                    self.assertEqual(record["status"], "reviewed")
                    facts = record["protocolFacts"]
                    self.assertEqual(facts["controlByteBits"], f"1010 {select} R/W")
                    self.assertEqual(facts["sequentialReadBoundaryBytes"], boundary)
        for model, protected in (("MIC24AA024", 256), ("MIC24AA025", 0), ("MIC24C02C", 128)):
            self.assertEqual(self.reviews[model]["protocolFacts"]["wpHighProtectedBytes"], protected)

    def test_microchip_spi_address_and_signature_lengths(self):
        for family in ("25AA", "25LC"):
            for prefix in ("", "_"):
                for suffix, size, cycle in (("512", 2, 5), ("1024", 3, 6)):
                    model = prefix + family + suffix
                    with self.subTest(model=model):
                        record = self.reviews[model]
                        self.assertEqual(record["status"], "reviewed")
                        facts = record["protocolFacts"]
                        self.assertEqual(facts["addressBytes"], size)
                        self.assertEqual(facts["maxWriteCycleMs"], cycle)
                        self.assertEqual(facts["electronicSignature"],
                                         dict(command="AB", dummyBytes=size, response="29"))
                        self.assertEqual(self.chips[model]["idMatch"], [])
                for suffix in ("040", "040A"):
                    facts = self.reviews[prefix + family + suffix]["protocolFacts"]
                    self.assertEqual((facts["addressBits"], facts["addressBytes"],
                                      facts["opcodeAddressMask"]), (9, 1, "08"))

    def test_pdf_inventory_distinguishes_citations_from_unused_documents(self):
        folder = ROOT / "datasheets"
        rows = json.loads((folder / "document-review.json").read_text(encoding="utf-8"))
        index = {row["path"]: row for row in rows}
        self.assertEqual(len(index), len(rows))
        self.assertEqual(set(index), {path.relative_to(ROOT).as_posix() for path in folder.rglob("*.pdf")})
        cited = set()
        for record in self.review["chips"]:
            for doc in record["documents"]:
                cited.add(doc["path"])
                self.assertEqual(index[doc["path"]]["pageCount"], doc["pageCount"])
        self.assertEqual(cited, {p for p, row in index.items() if row["role"] == "cited"})
        for path, row in index.items():
            with self.subTest(path=path):
                self.assertGreater(row["pageCount"], 0)
                self.assertIn(row["role"], ("cited", "same-text", "supplementary", "reference-book", "excluded"))
                if row["role"] in ("supplementary", "excluded"):
                    self.assertTrue(row["subject"])
                if row["role"] == "supplementary" or "page" in row:
                    self.assertTrue(1 <= row["page"] <= row["pageCount"])
                if row["role"] == "same-text" or "sameTextAs" in row:
                    other = index[row["sameTextAs"]]
                    self.assertNotIn("sameTextAs", other)
                    self.assertEqual(row["pageCount"], other["pageCount"])

    def test_documented_capacity_identification_and_selected_supply(self):
        for chip, record in zip(self.catalog["chips"], self.review["chips"]):
            with self.subTest(key=chip["key"]):
                values = record.get("verifiedValues", {})
                bus = values.get("bus")
                if isinstance(bus, dict):
                    bus = bus.get("value")
                if isinstance(bus, str):
                    self.assertEqual(bus, chip["bus"])
                capacity = values.get("geometry.capacityBytes", values.get("capacityBytes"))
                if isinstance(capacity, dict):
                    capacity = capacity["value"]
                if "geometry.capacityBytes" in record["reviewedFields"]:
                    self.assertIsNotNone(capacity)
                if capacity is not None:
                    self.assertEqual(chip["geometry"]["capacityBytes"], capacity)
                if "geometry.pageBytes" in record["reviewedFields"] or "pageBytes" in values:
                    page = values.get("geometry.pageBytes", values.get("pageBytes"))
                    if isinstance(page, dict):
                        page = page["value"]
                    self.assertEqual(chip["geometry"]["pageBytes"], page)
                identifiers = values.get("idMatch")
                if isinstance(identifiers, dict):
                    identifiers = identifiers.get("value")
                if isinstance(identifiers, list):
                    self.assertEqual(chip["idMatch"], identifiers)
                identifier = values.get("idMatch.value")
                if isinstance(identifier, str):
                    self.assertIn(identifier, [match["value"] for match in chip["idMatch"]])
                jedec = values.get("jedecId")
                if jedec and chip["model"] == "SST25VF040B.REMS":
                    self.assertEqual(jedec, "BF258D")
                    self.assertEqual(values["remsId"], "BF8D")
                    self.assertEqual(chip["idMatch"], [])
                elif jedec:
                    ids = [match["value"] for match in chip["idMatch"]]
                    if jedec not in ids and chip["manufacturer"].upper() == "GIGADEVICE":
                        self.assertEqual(jedec[6:], "FF")
                        jedec = jedec[:6]
                    self.assertIn(jedec, ids)
                selected = chip["voltageMv"]["selected"]
                if not selected:
                    self.assertNotIn("voltageMv.selectedValid", record["reviewedFields"])
                    self.assertNotIn("voltageMv.selectedValid", values)
                if "voltageMv.selected" in values:
                    self.assertEqual(values["voltageMv.selected"]["value"], selected)
                if "voltageMv.selectedValid" in values:
                    valid = values["voltageMv.selectedValid"]
                    self.assertIs(valid["value"] if isinstance(valid, dict) else valid, True)
                for field in ("voltageMv", "voltageMv.operatingRange", "voltageOperatingRangeMv", "voltageWriteOperatingRangeMv"):
                    supply = values.get(field, {})
                    supply = supply.get("value", supply)
                    if selected and "min" in supply and "max" in supply:
                        self.assertLessEqual(supply["min"], selected)
                        self.assertLessEqual(selected, supply["max"])

    def test_generic_eeprom_address_frames_and_page_options(self):
        for model in ("24C00", "_24C00"):
            self.assertEqual(self.chips[model]["geometry"], dict(capacityBytes=16, pageBytes=1))
            self.assertEqual(self.reviews[model]["verifiedValues"]["ignoredControlBits"], 3)
        self.assertEqual(self.chips["_24C00"]["i2cRead"]["pinAddressBits"], 0)
        self.assertEqual(self.chips["_24C01"]["i2cRead"]["pinAddressBits"], 3)
        for model in ("24C01_no_addr", "_24C01_no_addr", "AT24C01_no_addr"):
            self.assertEqual(self.chips[model]["i2cRead"]["controlByteAddressBits"], 7)
            self.assertEqual(self.chips[model]["i2cRead"]["wordAddressBytes"], 0)
            self.assertEqual(self.chips[model]["geometry"], dict(capacityBytes=128, pageBytes=4))
            self.assertEqual(self.reviews[model]["verifiedValues"]["wordAddressBytes"], 0)
        for density, alternatives in (("01", {8, 16}), ("1024", {128, 256}), ("2048", {256})):
            model = "24C" + density
            self.assertEqual(self.chips[model]["geometry"]["capacityBytes"], int(density) * 128)
            sizes = self.reviews[model]["verifiedValues"]["physicalPageBytesByModel"]
            self.assertEqual(set(sizes.values()), alternatives)

    def test_microchip_unsuffixed_page_writes_use_an536(self):
        for model, size in (("24LC01", 8), ("24LC02", 8), ("24LC04", 16), ("24LC08", 16), ("24LC16", 16)):
            record = self.reviews[model]
            self.assertIn("DS00536C", record["documents"][0]["version"])
            self.assertEqual(record["verifiedValues"]["geometry.pageBytes"], size)
            self.assertNotIn("voltageMv.operatingRange", record["verifiedValues"])
            self.assertEqual("geometry.capacityBytes" in record["reviewedFields"], model != "24LC08")
        self.assertEqual(self.reviews["24LC16"]["verifiedValues"]["addressFrame"]["addressBits"], 11)

    def test_microchip_1992_unsuffixed_lc_parts_have_exact_manual_evidence(self):
        for model, first, capacity, page, word, block, wp in (
                ("24LC01", 328, 128, 8, 7, 0, False), ("24LC02", 336, 256, 8, 8, 0, True),
                ("24LC04", 344, 512, 16, 8, 1, True), ("24LC16", 352, 2048, 16, 8, 3, True)):
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                doc = next(d for d in review["documents"] if d.get("id") == "DS00018E")
                self.assertEqual(doc["model"], model)
                self.assertEqual(doc["sourceType"], "manufacturer data book")
                self.assertEqual(doc["pages"], list(range(first, first + 8)))
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=page))
                facts = review["protocolFacts"]
                self.assertEqual((facts["wordAddressBits"], facts["bankAddressBits"]), (word, block))
                self.assertEqual(facts["wpPin"], wp)
                self.assertEqual((facts["maxClockHz"], facts["writeCycleMaxMs"]), (100000, 10))
                self.assertEqual(review["status"], "reviewed")
        legacy08 = self.reviews["24LC08"]
        self.assertFalse(any(d.get("id") == "DS00018E" for d in legacy08["documents"]))
        self.assertIn("Capacity and exact address frame", legacy08["remainingFields"][0])

    def test_microchip_package_exceptions_and_disputed_read_boundary(self):
        for prefix in ("", "MIC"):
            for model in ("24AA04", "24AA08"):
                facts = self.reviews[prefix + model]["protocolFacts"]
                self.assertTrue(facts["wpPin"])
                self.assertEqual(facts["packageException"], dict(package="CS16K", wpPin=False, wpHighProtectedBytes=0))
            for model in ("24AA32", "24LC32"):
                record = self.reviews[prefix + model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertNotIn("sequentialReadBoundaryBytes", record["protocolFacts"])
                self.assertTrue(any("07FFh" in reason for reason in record["remainingFields"]))
            for density, page in ((64, 3), (128, 3), (256, 4), (512, 3)):
                for series in ("AA", "LC", "FC"):
                    record = self.reviews[f"{prefix}24{series}{density}"]
                    self.assertIn(page, record["verifiedValues"]["acLimitsByDocument"][0]["pages"])

    def test_issi_eeprom_control_byte_and_write_protection(self):
        for density, pins, blocks in ((1, 3, 0), (2, 3, 0), (4, 2, 1), (8, 1, 2), (16, 0, 3),
                                      (32, 3, 0), (64, 3, 0), (128, 2, 0), (256, 3, 0)):
            values = self.reviews[f"IS24C{density:02}"]["verifiedValues"]
            frame = values["addressFrame"]
            self.assertEqual((frame["pinAddressBits"], frame["blockAddressBits"]), (pins, blocks))
            self.assertEqual(frame["wordAddressBytes"], 1 if density <= 16 else 2)
            self.assertEqual(values["writeProtection"]["wpHigh"], "upper half" if density == 16 else "entire array")
            self.assertEqual(values["acTableLimits"][1]["maxWriteCycleMs"], 10 if density == 256 else 5)
            facts = self.reviews[f"IS24C{density:02}"]["protocolFacts"]
            self.assertEqual(facts["sequentialReadBoundaryBytes"], density * 128)
            self.assertEqual(facts["wpHighProtectedBytes"], density * (64 if density == 16 else 128))

    def test_holtek_address_windows_and_protection(self):
        for model, length in (("HT24C04", 256), ("HT24LC04", 512)):
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(facts["sequentialReadBoundaryBytes"], length)
            self.assertEqual(facts["wpHighProtectedBytes"], length)
        self.assertEqual(self.reviews["HT24LC32"]["protocolFacts"]["maxClockHz"], 1000000)
        self.assertEqual(self.reviews["HT24LC64"]["status"], "reviewed")
        self.assertNotIn("i2cRead", self.chips["HT24LC64"])

    def test_issi_parallel_autoselect_and_write_buffer(self):
        for suffix, identifiers, size in (("064B", ["9D7E1000"], 256), ("064T", ["9D7E1001"], 256),
                                          ("064H/L", ["9D7E0C01", "9D7E0C00"], 256), ("128H/L", ["9D7E2101"], 64)):
            model = "IS29GL" + suffix
            self.assertEqual(self.chips[model]["idMatch"], [dict(value=i, mask="FFFFFFFF") for i in identifiers])
            self.assertEqual(self.chips[model]["geometry"]["pageBytes"], size)
            self.assertEqual(self.reviews[model]["verifiedValues"]["readPageBytes"], 16)

    def test_st_i2c_write_boundaries_and_address_bits(self):
        for model, page, banks in (("M24M01", 128, 1), ("M24M02", 256, 2)):
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(self.chips[model]["geometry"]["pageBytes"], page)
            self.assertEqual(facts["pageWriteBytes"], page)
            self.assertEqual((facts["wordAddressBits"], facts["bankAddressBits"]), (16, banks))
        for model in ("ST24C16", "ST25C16"):
            facts = self.reviews[model]["protocolFacts"]
            self.assertTrue(facts["pageWriteRequiresModeLow"])
            self.assertEqual(facts["multibyteCrossRowMaximumMs"], 20)
            self.assertNotIn("i2cRead", self.chips[model])

    def test_reviewed_identification_and_write_units(self):
        for model, identifier, capacity, page in (
            ("EN25D16", "1C3015", 2097152, 256),
            ("EN25Q16", "1C3015", 2097152, 256),
            ("EN25Q32", "1C3316", 4194304, 256),
            ("EN25Q32A", "1C3016", 4194304, 256),
            ("F25S04PA", "8C3013", 524288, 256),
            ("AT25DF021A", "1F4301", 262144, 256),
            ("GD25WD20C", "C86412", 262144, 256),
            ("GD25WD40C", "C86413", 524288, 256),
            ("MX25U12835F", "C22538", 16777216, 256),
            ("MX35LF1G24AD", "C21403", 134217728, 2048),
            ("MX35LF2GE4AB", "C222", 268435456, 2048),
            ("MX35UF2GE4AC", "C2A201", 268435456, 2048),
            ("W25Q16.V", "EF4015", 2097152, 256),
        ):
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FF" * (len(identifier) // 2))])
                self.assertEqual(chip["geometry"]["capacityBytes"], capacity)
                self.assertEqual(chip["geometry"]["pageBytes"], page)
        for model, page in (("CAT24C128", 64), ("M95010", 16), ("M95020", 16), ("M95040", 16),
                            ("AT24C1024", 256), ("24LC32", 32), ("MX29GL128F", 64),
                            ("AK93C45A_16bits", 2), ("AK93C55A_16bits", 2),
                            ("AK93C65A_16bits", 2), ("AK93C75A_16bits", 2)):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], page)
        for density in ("020", "040", "080", "016", "032", "064", "128", "256"):
            with self.subTest(density=density):
                self.assertEqual(self.chips["IS25WP" + density + "_1.8V"]["geometry"],
                                 self.chips["IS25WP" + density]["geometry"])

    def test_write_boundaries_and_restricted_operations(self):
        values = self.reviews["24LC32"]["verifiedValues"]
        self.assertEqual(values["physicalPageBytes"]["value"], 8)
        self.assertEqual(values["writeCacheBytes"]["value"], 64)
        self.assertEqual(self.chips["M35080"]["geometry"], dict(capacityBytes=1024, pageBytes=32))
        self.assertEqual(self.reviews["M35080"]["verifiedValues"]["incrementalArea"]["lengthBytes"], 32)
        self.assertNotIn("profile", self.chips["M35080"])
        self.assertEqual(self.chips["IS93C56@16"]["geometry"]["pageBytes"], 2)
        self.assertEqual(self.reviews["IS93C56@8"]["status"], "pending")
        self.assertEqual(self.reviews["F25L08PA"]["verifiedValues"]["statusRegisters.writeEnableCommand"], "50")
        for model in ("F25L08PA", "FM25F005", "FM25F01"):
            status = self.chips[model]["statusRegisters"]
            self.assertEqual(status["protocol"], "datasheet-only")
            self.assertEqual(status["writeCommands"], [])
            self.assertEqual(status["registers"][0]["editableMask"], "00")

    def test_at25pe_reversible_page_sizes(self):
        for density, count, binary, optional in ((20, 1024, 256, 264), (40, 2048, 256, 264),
                                                 (80, 4096, 256, 264), (16, 4096, 512, 528)):
            for page in (binary, optional):
                model = f"AT25PE{density}_page{page}"
                with self.subTest(model=model):
                    self.assertEqual(self.chips[model]["geometry"], dict(capacityBytes=count * page, pageBytes=page))
                    self.assertNotIn("statusRegisters", self.chips[model])
                    record = self.reviews[model]
                    self.assertEqual(record["verifiedValues"]["dataflashStatusReadCommand"], "D7")
                    self.assertEqual(record["verifiedValues"]["dataflashPageSizeBit0"], int(page == binary))
                    self.assertTrue(record["protocolFacts"]["pageModes"]["reversible"])

    def test_mx35_parameter_pages_and_ordering_options(self):
        for model, record in self.reviews.items():
            if not model.startswith("MX35"):
                continue
            with self.subTest(model=model):
                values = record["verifiedValues"]
                block = values["nandGeometry.eraseBlockBytes"]["value"]
                self.assertEqual(block, values["nandGeometry.pagesPerBlock"]["value"] * 2048)
                self.assertEqual(block * values["nandGeometry.blocksPerDevice"]["value"],
                                 self.chips[model]["geometry"]["capacityBytes"])
                if "byOrderingSuffix" in values["readId"]:
                    self.assertEqual(set(values["readId"]["byOrderingSuffix"].values()),
                                     {match["value"] for match in self.chips[model]["idMatch"]})
                else:
                    self.assertEqual(values["readId"]["value"], values["idMatch.value"])
                self.assertEqual(record["protocolFacts"]["writableFeatureAddresses"], ["A0", "B0"])
                self.assertEqual(record["protocolFacts"]["badBlockMarker"],
                                 dict(pageIndices=[0, 1], column=2048, value="00"))
        values = self.reviews["MX35LF2GE4AD"]["verifiedValues"]
        self.assertEqual(values["nandGeometry.oobBytesByMode"]["value"],
                         dict(conventionalEccEnabled=64, conventionalEccDisabled=128, continuous=0))
        variants = self.reviews["MX35LF2G24AD"]["verifiedValues"]["readId.byOrderingSuffix"]["value"]
        self.assertEqual(variants["Z4I"], dict(id="C22403", planeSelectRequired=True))
        self.assertEqual(variants["Z4I8"], dict(id="C26403", planeSelectRequired=False))
        self.assertEqual(self.chips["MX35LF2G24AD"]["idMatch"],
                         [dict(value=value, mask="FFFFFF") for value in ("C22403", "C26403")])
        self.assertEqual(self.reviews["MX35LF2G24AD"]["protocolFacts"]["columnBit12ByOrderCode"],
                         dict(Z4I="RA[6]", Z4I8="ignored"))

    def test_mx35lf2ge4ab_uses_exact_2gb_datasheet(self):
        chip, record = self.chips["MX35LF2GE4AB"], self.reviews["MX35LF2GE4AB"]
        document, = record["documents"]
        self.assertEqual(record["status"], "reviewed")
        self.assertEqual(document["path"], "datasheets/macronix/MX35LF2GE4AB-3V-2Gb-v1.8.pdf")
        self.assertEqual(document["version"], "PM2128 Rev. 1.8, December 31, 2019")
        self.assertEqual(document["pageCount"], 51)
        self.assertEqual(record["verifiedValues"]["idMatch.value"], "C222")
        self.assertIn("statusRegisters.layout", record["reviewedFields"])
        registers = chip["statusRegisters"]["registers"]
        self.assertEqual([register["readCommand"] for register in registers], ["0FA0", "0FB0", "0FC0"])
        self.assertEqual(registers[2]["bits"], ["OIP", "WEL", "E_FAIL", "P_FAIL", "ECC_S0", "ECC_S1", "", ""])
        self.assertEqual(chip["statusRegisters"]["writeCommands"],
                         [dict(command="1FA0", registers=[0]), dict(command="1FB0", registers=[1])])
        self.assertEqual(record["protocolFacts"]["ecc"]["statusMask"], "30")

    def test_gigadevice_64mbit_selection_guide_supply_limits(self):
        for model, minimum in (("GD25VE64C", 2100), ("GD25VQ64C", 2300)):
            record = self.reviews[model]
            self.assertEqual(record["documents"][0]["model"], model)
            values = record["verifiedValues"]
            self.assertEqual(values["voltageMv.operatingRange"], {"min": minimum, "max": 3600})
            self.assertEqual(values["geometry.capacityBytes"], 8388608)
            self.assertEqual(values["organizationBytes"], [4096, 32768, 65536])

    def test_fmsh_table_evidence_is_limited_to_listed_parts_and_fields(self):
        for chip, record in zip(self.catalog["chips"], self.review["chips"]):
            for doc in record["documents"]:
                if doc["path"].startswith("datasheets/fudan/FMSH-SPI-"):
                    self.assertIn(chip["manufacturer"], ("FM", "FMSH", "Fudan"))
                    if chip["manufacturer"] == "Fudan":
                        self.assertTrue(any(
                            item.get("model") == chip["model"]
                            and item.get("publisher") == "Shanghai Fudan Microelectronics Group Co., Ltd."
                            and item.get("url", "").startswith("https://eng.fmsh.com/nvm/")
                            for item in record["documents"]
                        ))
                    self.assertEqual(doc["model"], chip["model"])
                    self.assertEqual(doc["sourceType"], "manufacturer web table excerpt")
                    if len(record["documents"]) == 1:
                        self.assertTrue({"idMatch", "idMatch.value", "geometry.pageBytes"}.isdisjoint(
                            record["reviewedFields"]))
        for model, clock, ecc in (("FM25G02B", 108000000, "8bit"), ("FM25G02C", 88000000, "4bit")):
            values = self.reviews[model]["verifiedValues"]
            self.assertEqual(values["geometry.capacityBytes"], 268435456)
            self.assertEqual((values["maxClockHz"], values["eccTableEntry"]), (clock, ecc))
        for model, low, high in (("FM25LG01B", 1700, 1950), ("FM25W128", 1650, 3600)):
            values = self.reviews[model]["verifiedValues"]
            self.assertEqual(values["voltageMv.operatingRange"], dict(min=low, max=high))

    def test_st_m50fw040_byte_programming_and_fwh_register_map(self):
        chip, record = self.chips["M50FW040"], self.reviews["M50FW040"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="20002C", mask="FFFFFF")])
        self.assertEqual(chip["clockHz"], 0)
        self.assertNotIn("profile", chip)
        self.assertNotIn("timeoutsMs", chip)
        facts = record["protocolFacts"]
        self.assertEqual(facts["transferBytes"], dict(read=[1], write=[1]))
        self.assertEqual(facts["commands"]["identify"], ["90", "98"])
        self.assertEqual(facts["commands"]["programSetup"], ["40", "10"])
        self.assertEqual(facts["commands"]["blockErase"], ["20", "D0"])
        self.assertNotIn("chipErase", facts["commands"])
        self.assertEqual(facts["eraseGeometry"], dict(blockBytes=65536, blockCount=8, pages=[1, 16]))
        self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"],
                         ["FB80002", "FB90002", "FBA0002", "FBB0002",
                          "FBC0002", "FBD0002", "FBE0002", "FBF0002"])
        self.assertEqual(facts["blockProtection"]["powerUpHex"], "01")
        self.assertEqual(facts["registers"]["manufacturerAddress"], "FBC0000")
        self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 200)
        self.assertEqual(facts["operationTiming"]["blockEraseVppVccMaxMs"], 10000)
        self.assertEqual(facts["operationTiming"]["blockEraseVpp12MaxMs"], 8000)
        self.assertEqual(facts["clock"]["periodMinNs"], 30)
        self.assertEqual(record["status"], "reviewed")
        self.assertFalse(record["remainingFields"])
        self.assertEqual(record["documents"][1]["version"], "October 2006 Rev 9")
        self.assertEqual(record["documents"][1]["pageCount"], 53)

    def test_st_m50fw080_quadruple_programming_and_chip_erase_limits(self):
        chip, record = self.chips["M50FW080"], self.reviews["M50FW080"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=1048576, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="20002D", mask="FFFFFF")])
        self.assertEqual(chip["clockHz"], 0)
        self.assertNotIn("profile", chip)
        self.assertNotIn("timeoutsMs", chip)
        facts = record["protocolFacts"]
        self.assertEqual(facts["transferBytes"], dict(read=[1], write=[1]))
        self.assertEqual(facts["eraseGeometry"]["blockCount"], 16)
        self.assertEqual(facts["commands"]["quadrupleByteProgramSetup"], "30")
        self.assertEqual(facts["commands"]["quadrupleByteProgramSupportedModes"], ["A/A Mux"])
        self.assertEqual(facts["commands"]["chipErase"], ["80", "10"])
        self.assertEqual(facts["commands"]["chipEraseSupportedModes"], ["A/A Mux"])
        self.assertFalse(facts["commands"]["chipEraseSuspendSupported"])
        quadruple = facts["programPolicy"]["quadrupleByteProgram"]
        self.assertEqual(quadruple["textAndCommandTableAddressBits"], ["A0", "A10"])
        self.assertEqual(quadruple["flowchartAddressBits"], ["A0", "A1"])
        self.assertFalse(quadruple["addressRuleSelected"])
        self.assertFalse(quadruple["configured"])
        self.assertTrue(quadruple["requiresVppHigh"])
        self.assertEqual(facts["operationTiming"]["quadrupleByteProgramMaxUs"], 200)
        self.assertEqual(facts["operationTiming"]["chipEraseTypicalMs"], 9000)
        self.assertFalse(facts["operationTiming"]["chipEraseMaximumSpecified"])
        self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"][0], "FB00002")
        self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"][-1], "FBF0002")
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(record["verification"]["sourceConflicts"][0]["pages"], [24, 27, 50])
        self.assertEqual(record["documents"][1]["version"], "October 2006 Rev 10")
        self.assertEqual(record["documents"][1]["pageCount"], 56)

    def test_st_m50fw016_multibyte_fwh_transfers_and_programming(self):
        chip, record = self.chips["M50FW016"], self.reviews["M50FW016"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=2097152, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="20002E", mask="FFFFFF")])
        self.assertEqual(chip["clockHz"], 0)
        self.assertNotIn("profile", chip)
        facts = record["protocolFacts"]
        self.assertEqual(facts["transferBytes"], dict(read=[1, 4, 16, 128], write=[1, 4]))
        self.assertEqual(facts["interface"]["readSizeFields"], {"1": "0000", "4": "0010",
                                                              "16": "0100", "128": "0111"})
        self.assertEqual(facts["programPolicy"]["quadrupleByteProgram"]["supportedModes"], ["FWH", "A/A Mux"])
        self.assertEqual(facts["programPolicy"]["quadrupleByteProgram"]["fwhBusWriteOperations"], 2)
        self.assertEqual(facts["programPolicy"]["quadrupleByteProgram"]["aaMuxBusWriteOperations"], 5)
        self.assertEqual(facts["registers"]["multiByteReadLow"], dict(address="FBC0005", defaultHex="4A"))
        self.assertEqual(facts["registers"]["multiByteWriteLow"], dict(address="FBC0007", defaultHex="02"))
        self.assertEqual(facts["blockProtection"]["registerCount"], 32)
        self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"][0], "FA00002")
        self.assertEqual(facts["operationTiming"]["chipEraseTypicalMs"], 18000)
        self.assertFalse(facts["operationTiming"]["chipEraseMaximumSpecified"])
        self.assertEqual(record["verifiedValues"]["physicalPin39"], "RFU")
        self.assertEqual(record["documents"][1]["version"], "July 2004 Preliminary Data Rev 6.0")
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(record["verification"]["sourceConflicts"][0]["field"], "completionPollingPseudocode")

    def test_st_m50fw002_boot_blocks_multibyte_reads_and_protection(self):
        chip, record = self.chips["M50FW002"], self.reviews["M50FW002"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=262144, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="200029", mask="FFFFFF")])
        self.assertEqual(chip["clockHz"], 0)
        self.assertNotIn("profile", chip)
        facts = record["protocolFacts"]
        self.assertEqual(facts["transferBytes"], dict(read=[1, 16, 32], write=[1]))
        self.assertEqual(facts["interface"]["readSizeFields"], {"1": "0000", "16": "0100", "32": "0101"})
        self.assertTrue(facts["interface"]["subsequentReadBytesRepeatWaitSyncAndDataCycles"])
        self.assertEqual(facts["eraseGeometry"]["blockSizesAscendingAddress"],
                         [65536, 65536, 65536, 32768, 8192, 8192, 16384])
        self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"],
                         ["FBC0002", "FBD0002", "FBE0002", "FBF0002", "FBF8002", "FBFA002", "FBFC002"])
        self.assertEqual(facts["blockProtection"]["topBootBytes"], 16384)
        self.assertEqual(facts["operationTiming"]["chipEraseTypicalMs"], 3000)
        self.assertEqual(facts["operationTiming"]["block64KiB"]["eraseVppVccMaxMs"], 10000)
        self.assertEqual(facts["programPolicy"]["quadrupleByteProgram"]["addressBits"], ["A0", "A1"])
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(record["verification"]["sourceConflicts"][0]["field"], "completionPollingPseudocode")

    def test_st_m50lpw116_boot_sector_lock_groups_and_lpc_addresses(self):
        chip, record = self.chips["M50LPW116"], self.reviews["M50LPW116"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=2097152, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="200030", mask="FFFFFF")])
        self.assertEqual(chip["clockHz"], 0)
        self.assertNotIn("profile", chip)
        facts = record["protocolFacts"]
        self.assertEqual(facts["transferBytes"], dict(read=[1], write=[1]))
        self.assertEqual(facts["interface"]["deviceIdAddressBits"], [25, 24, 23, 21])
        self.assertTrue(facts["interface"]["addressIdsAreInverseOfStrapping"])
        self.assertEqual(facts["interface"]["memoryRegisterSelectBit"], 22)
        self.assertEqual(facts["interface"]["cycleType"], dict(read="0100", write="011X"))
        self.assertEqual(facts["eraseGeometry"]["blockSizesAscendingAddress"],
                         [4096] * 16 + [65536] * 30 + [32768, 8192, 8192, 16384])
        self.assertEqual(facts["blockProtection"]["registerCount"], 35)
        self.assertEqual(facts["blockProtection"]["lockRegisterBlockGroupsAscending"][0], list(range(16)))
        self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"][0], "FFA00002")
        self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"][-4:],
                         ["FFBF0002", "FFBF8002", "FFBFA002", "FFBFC002"])
        self.assertEqual(facts["programPolicy"]["quadrupleByteProgram"]["supportedModes"], ["A/A Mux"])
        self.assertEqual(facts["registers"]["deviceAddress"], "FFBC0001")
        self.assertEqual(record["documents"][1]["version"], "April 2005 Rev 6.0")
        self.assertEqual(record["documents"][1]["pageCount"], 43)
        self.assertEqual(record["verifiedValues"]["physicalPin39"], "RFU")
        self.assertEqual(record["status"], "reviewed")
        self.assertFalse(record["remainingFields"])

    def test_st_m50lpw080_two_id_inputs_and_program_address_constraints(self):
        chip, record = self.chips["M50LPW080"], self.reviews["M50LPW080"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=1048576, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="20002F", mask="FFFFFF")])
        self.assertEqual(chip["clockHz"], 0)
        self.assertNotIn("profile", chip)
        facts = record["protocolFacts"]
        self.assertEqual(facts["interface"]["deviceIdAddressBits"], [21, 20])
        self.assertEqual(facts["interface"]["idSelectionBits"], 2)
        self.assertEqual(facts["interface"]["fixedUpperAddressBits"], [31, 23])
        self.assertEqual(facts["interface"]["cycleType"], dict(read="010X", write="011X"))
        self.assertFalse(facts["identification"]["mappedIdentificationRegistersDocumented"])
        self.assertNotIn("manufacturerAddress", facts["registers"])
        self.assertEqual(facts["blockProtection"]["registerCount"], 16)
        self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"][0], "FFB00002")
        self.assertEqual(facts["programPolicy"]["quadrupleByteProgram"]["addressBitsAsPrinted"], ["A0", "A10"])
        self.assertFalse(facts["programPolicy"]["quadrupleByteProgram"]["addressRuleSelected"])
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual({c["field"] for c in record["verification"]["sourceConflicts"]},
                         {"completionPollingPseudocode", "quadrupleByteProgramAddressRule"})

    def test_st_m50flw040_sector_geometry_and_block_wide_protection(self):
        for suffix, device, sector_blocks in (("A", "08", [0, 6, 7]), ("B", "28", [0, 1, 7])):
            with self.subTest(suffix=suffix):
                model = "M50FLW040" + suffix
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="2000" + device, mask="FFFFFF")])
                self.assertEqual(chip["clockHz"], 0)
                self.assertNotIn("profile", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["eraseGeometry"]["sectorizedBlockIndices"], sector_blocks)
                self.assertEqual(facts["eraseGeometry"]["sectorCount"], 48)
                self.assertEqual(facts["blockProtection"]["registerCount"], 8)
                self.assertEqual(facts["blockProtection"]["scope"], "64 KiB block")
                self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"],
                                 ["FB80002", "FB90002", "FBA0002", "FBB0002",
                                  "FBC0002", "FBD0002", "FBE0002", "FBF0002"])
                self.assertEqual(facts["interface"]["lpc"]["idPins"], ["ID0", "ID1", "ID2"])
                self.assertEqual(facts["interface"]["lpc"]["idAddressBits"], [19, 20, 21])
                self.assertEqual(facts["interface"]["fwh"]["transferBytes"],
                                 dict(read=[1, 2, 4, 16, 128], write=[1, 2, 4]))
                self.assertEqual(facts["commands"]["fwhMultipleByteProgramSetup"], ["40", "10"])
                self.assertEqual(facts["commands"]["aaMuxQuadrupleByteProgramSetup"], "30")
                self.assertEqual(facts["commands"]["sectorErase"], ["32", "D0"])
                self.assertEqual(facts["operationTiming"]["sectorEraseVppVccMaxMs"], 5000)
                self.assertEqual(facts["operationTiming"]["chipEraseTypicalMs"], 5000)
                self.assertEqual(record["status"], "reviewed")

    def test_st_m50flw080_sector_locks_and_variant_packages(self):
        for suffix, device, sector_blocks in (("A", "80", [0, 14, 15]), ("B", "81", [0, 1, 15])):
            with self.subTest(suffix=suffix):
                model = "M50FLW080" + suffix
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=1048576, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="2000" + device, mask="FFFFFF")])
                self.assertEqual(chip["clockHz"], 0)
                self.assertNotIn("profile", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["eraseGeometry"]["sectorizedBlockIndices"], sector_blocks)
                self.assertEqual(facts["blockProtection"]["registerCount"], 61)
                self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"][:2],
                                 ["FB00002", "FB01002"])
                self.assertEqual(facts["blockProtection"]["lockRegisterAddressesAscending"][-2:],
                                 ["FBFE002", "FBFF002"])
                self.assertTrue(facts["blockProtection"]["sectorizedBlockEraseRequiresEverySectorUnlocked"])
                self.assertEqual(facts["interface"]["lpc"]["idPins"], ["ID2", "ID3"])
                self.assertEqual(facts["interface"]["lpc"]["reservedIdPins"], ["ID0", "ID1"])
                self.assertEqual(facts["interface"]["lpc"]["idAddressBits"], [20, 21])
                self.assertEqual(facts["operationTiming"]["chipEraseTypicalMs"], 10000)
                self.assertFalse(facts["operationTiming"]["chipEraseMaximumSpecified"])
                self.assertNotIn("resetDuringWriteMaxUs", facts["reset"])
                self.assertNotIn("resetInactiveMaxNs", facts["reset"])
                packages = record["verifiedValues"]["orderingScheme"]["packageCodes"]
                self.assertEqual(set(packages), {"K", "NB", "N"} if suffix == "A" else {"K", "N"})
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["remainingFields"], [])

    def test_intel_fwh_and_amic_lpc_byte_programming_and_timing_scope(self):
        for model, device, capacity in (("AT82802AB", "AD", 524288), ("82802AC", "AC", 1048576),
                                         ("A49LF040A", "9D", 524288)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=1))
                self.assertEqual(chip["clockHz"], 0)
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["identification"]["device"], device)
                self.assertEqual(facts["eraseGeometry"]["blockBytes"], 65536)
                self.assertEqual(facts["transferBytes"], dict(read=[1], write=[1]))
                self.assertEqual(facts["clock"]["periodMinNs"], 30)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertTrue(record["verification"]["sourceConflicts"])
                if model == "A49LF040A":
                    self.assertEqual(chip["idMatch"], [dict(value="37009D", mask="FFFFFF")])
                    self.assertEqual(facts["commands"]["blockEraseFinal"], ["30", "50"])
                    self.assertEqual(facts["commands"]["chipEraseSupportedModes"], ["A/A Mux"])
                    self.assertEqual(facts["operationTiming"]["documentedMode"], "A/A Mux")
                    self.assertEqual(facts["operationTiming"]["blockEraseMaxMs"], 8000)
                    self.assertFalse(facts["operationTiming"]["lpcMaximumSpecified"])
                else:
                    self.assertEqual(chip["idMatch"], [dict(value="8900" + device, mask="FFFFFF")])
                    self.assertEqual(facts["commands"]["blockErase"], ["20", "D0"])
                    self.assertEqual(facts["interface"]["addressBits"], 28)
                    self.assertEqual(facts["interface"]["startFields"], {"read": "1101", "write": "1110"})
                    self.assertEqual(facts["operationTiming"]["vpp3V3"]["byteProgramMaxUs"], 300)
                    self.assertEqual(facts["operationTiming"]["vpp3V3"]["blockEraseMaxMs"], 6000)
                    self.assertEqual(facts["operationTiming"]["vpp12"]["byteProgramMaxUs"], 125)
                    self.assertEqual(facts["operationTiming"]["vpp12"]["blockEraseMaxMs"], 4000)
                    self.assertFalse(facts["peripherals"]["rngExecutorConfigured"])

    def test_sst_lpc_byte_programming_addressing_and_register_variants(self):
        for model, device, capacity, block in (
                ("SST49LF020", "61", 262144, 16384), ("SST49LF020A", "52", 262144, 16384),
                ("SST49LF040", "51", 524288, 65536), ("SST49LF040B", "50", 524288, 65536),
                ("SST49LF080A", "5B", 1048576, 65536), ("SST49LF160C", "4C", 2097152, None)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="BF00" + device, mask="FFFFFF")])
                self.assertEqual((chip["bus"], chip["clockHz"]), ("LPC", 0))
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["identification"]["device"], device)
                self.assertEqual(facts["eraseGeometry"]["sectorBytes"], 4096)
                self.assertEqual(sum(facts["eraseGeometry"]["blockSizesAscendingAddress"]), capacity)
                self.assertEqual(facts["transferBytes"], dict(read=[1], write=[1]))
                self.assertEqual(facts["clock"]["periodMinNs"], 30)
                self.assertEqual(facts["clock"]["highMinNs"], 11)
                self.assertEqual(facts["clock"]["lowMinNs"], 11)
                unresolved = model in ("SST49LF020", "SST49LF040", "SST49LF160C")
                self.assertEqual(record["status"], "fields-reviewed" if unresolved else "reviewed")
                self.assertEqual(len(record["remainingFields"]), int(unresolved))
                if block:
                    self.assertEqual(set(facts["eraseGeometry"]["blockSizesAscendingAddress"]), {block})
                    self.assertEqual(facts["commands"]["unlock"], [["5555", "AA"], ["2AAA", "55"]])
                    self.assertEqual(facts["commands"]["sectorEraseFinal"], "30")
                    self.assertEqual(facts["commands"]["blockEraseFinal"], "50")
                    self.assertEqual(facts["commands"]["chipEraseSupportedModes"], ["PP"])
                    self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 20)
                else:
                    self.assertEqual(facts["commands"]["sectorErase"], ["30", "D0"])
                    self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 10)
        locked = self.reviews["SST49LF040B"]["protocolFacts"]["blockProtection"]
        self.assertEqual((locked["registerCount"], locked["powerUpHex"], locked["lockDownMask"]), (8, "01", "02"))
        self.assertEqual(self.reviews["SST49LF040"]["protocolFacts"]["interface"]["memoryRegisterSelectBit"], 23)
        self.assertEqual(self.reviews["SST49LF080A"]["protocolFacts"]["interface"]["deviceIdAddressBits"], [24, 23, 21, 20])
        interface = self.reviews["SST49LF040"]["protocolFacts"]["interface"]
        self.assertEqual(interface["deviceIdDecodeByRegion"]["top"][0], "1111")
        self.assertEqual(interface["deviceIdDecodeByRegion"]["bottom"][0], "0001")
        self.assertTrue(interface["chipEnable"]["mustRemainLowDuringInternalWrite"])
        self.assertEqual(self.reviews["SST49LF040"]["protocolFacts"]["identification"]["registerAddresses"],
                         ["FF7C0000", "FF7C0001"])
        self.assertEqual(self.reviews["SST49LF160C"]["protocolFacts"]["interface"]["configurationPin"],
                         {"pin": "WP#/AAI", "VIL/VIH": "LPC", "VH": "AAI"})

    def test_sst_firmware_program_units_and_command_families(self):
        for model, device, capacity in (("SST49LF004C", "54", 524288), ("SST49LF008C", "59", 1048576),
                                        ("SST49LF016C", "5C", 2097152), ("SST49LF008A", "5A", 1048576)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="BF00" + device, mask="FFFFFF")])
                self.assertEqual(chip["clockHz"], 0)
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(len(record["remainingFields"]), 1)
                self.assertTrue(record["verification"]["sourceConflicts"])
                facts = record["protocolFacts"]
                self.assertEqual(facts["eraseGeometry"]["sectorBytes"], 4096)
                self.assertEqual(sum(facts["eraseGeometry"]["blockSizesAscendingAddress"]), capacity)
                self.assertEqual(facts["identification"]["device"], device)
                self.assertEqual(facts["blockProtection"]["powerUpHex"], "01")
                if model.endswith("C"):
                    self.assertEqual(facts["transferBytes"], dict(read=[1, 2, 4, 16, 128], write=[1, 2, 4]))
                    self.assertEqual(facts["commands"]["sectorErase"], ["30", "D0"])
                    self.assertEqual(facts["commands"]["blockErase"], ["20", "D0"])
                    self.assertEqual(facts["status"]["powerUpHex"], "80")
                    self.assertEqual(facts["securityId"]["userBytes"], 24)
                    self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 10)
                else:
                    self.assertEqual(facts["commands"]["unlock"], [["5555", "AA"], ["2AAA", "55"]])
                    self.assertEqual(facts["commands"]["sectorEraseFinal"], "30")
                    self.assertEqual(facts["commands"]["blockEraseFinal"], "50")
                    self.assertEqual(facts["commands"]["chipEraseSupportedModes"], ["PP"])
                    self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 20)
        for model in ("SST49LF004C", "SST49LF008C"):
            pda = self.reviews[model]["protocolFacts"]["protectedDataArea"]
            self.assertEqual((pda["sectorCount"], pda["sectorBytes"], pda["hiddenAfterReset"]), (3, 4096, True))
        self.assertNotIn("protectedDataArea", self.reviews["SST49LF016C"]["protocolFacts"])

    def test_atmel_lpc_fwh_byte_commands_and_mode_specific_protection(self):
        for model, device, capacity, sizes, lock_counts in (
                ("AT49LH002", "E9", 262144, [65536, 65536, 65536, 32768, 8192, 8192, 16384], (7, 7)),
                ("AT49LH004", "EE", 524288, [65536] * 7 + [16384, 8192, 8192, 32768], (8, 11)),
                ("AT49LH00B4", "ED", 524288, [8192, 8192, 16384, 32768] + [65536] * 7, (11, 11))):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["remainingFields"], [])
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="1F00" + device, mask="FFFFFF")])
                self.assertEqual((chip["manufacturer"], chip["bus"], chip["clockHz"]), ("Atmel", "LPC_FWH", 0))
                self.assertNotIn("profile", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["identification"]["device"], device)
                self.assertEqual(facts["identification"]["addresses"], [0, 1])
                self.assertEqual(facts["commands"]["byteProgramSetup"], ["40", "10"])
                self.assertEqual(facts["commands"]["sectorErase"], ["21", "D0"])
                self.assertEqual(facts["commands"]["uniformSectorErase"], ["20", "D0"])
                self.assertEqual(facts["eraseGeometry"]["sectorSizesAscendingAddress"], sizes)
                self.assertEqual(facts["eraseGeometry"]["uniformSectorBytes"], 65536)
                protection = facts["sectorProtection"]
                self.assertEqual((protection["fwhRegisterCount"], protection["lpcRegisterCount"]), lock_counts)
                self.assertEqual(protection["powerUpAndResetHex"], "01")
                self.assertEqual(protection["lockMasks"], dict(writeLock="01", lockDown="02", readLock="04"))
                self.assertEqual(facts["clock"]["periodMinNs"], 30)
                self.assertEqual(facts["clock"]["supportedMaximumHz"], 33000000)
                self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 50)
                self.assertEqual(facts["operationTiming"]["sectorEraseMaxMs"], 500)
                self.assertTrue(record["verifiedValues"]["orderingVariants"])
        grouped = self.reviews["AT49LH004"]["protocolFacts"]["sectorProtection"]
        self.assertEqual(grouped["fwhSharedSubsectorRegister"]["sectors"], [7, 8, 9, 10])
        self.assertEqual(grouped["fwhSharedSubsectorRegister"]["address"], "FFBF0002")

    def test_esmt_lb_nand_continuation_ids_and_die_addressing(self):
        for model, ident, dies, grades in (
            ("F50L1G41LB", "C8017F", 1, {"104": 104000000}),
            ("F50D1G41LB", "C8117F", 1, {"66": 66000000, "83": 83000000}),
            ("F50L2G41LB", "C80A7F", 2, {"104": 104000000}),
            ("F50D2G41LB", "C81A7F", 2, {"50": 50000000, "66": 66000000}),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                values, facts = record["verifiedValues"], record["protocolFacts"]
                self.assertEqual(chip["idMatch"], [dict(value=ident, mask="FFFFFF")])
                self.assertEqual(facts["readId"], dict(opcode="9F", addressBytes=1, addressHex="00",
                                 dummyBytes=0, responseHex=ident + "7F7F", responseLength=5))
                self.assertEqual(facts["readIdSummaryTableDataBytes"], 2)
                self.assertEqual(chip["geometry"], dict(capacityBytes=dies * 134217728, pageBytes=2048))
                self.assertEqual((values["nandGeometry.dies"], values["nandGeometry.blocksPerDie"],
                                  values["nandGeometry.oobBytes"]), (dies, 1024, 64))
                self.assertEqual(facts["maxClockHzBySpeedGrade"], grades)
                self.assertEqual((facts["rowAddressBitsPerDie"], facts["rowAddressBytes"],
                                  facts["columnAddressBytes"], facts["cacheReadDummyBytesAfterColumn"]), (16, 3, 2, 1))
                self.assertEqual(facts["cacheReadStartingColumnMaxAsPrinted"], 2011)
                self.assertFalse(facts["cacheReadWraps"])
                self.assertTrue(facts["programPagesAscendingWithinBlock"])
                self.assertTrue(facts["firstProgrammedPageNeedNotBeZero"])
                self.assertEqual((facts["pageProgramMaxUs"], facts["blockEraseMaxMs"],
                                  facts["pageReadMaxUs"]), (900, 10, dict(eccEnabled=100)))
                if dies == 2:
                    self.assertEqual(facts["dieSelection"]["opcode"], "C2")
                    self.assertEqual(facts["dieSelection"]["validDieIds"], ["00", "01"])
                    self.assertEqual(facts["dieSelection"]["inactiveDieAcceptsOnly"], ["C2", "FF"])
                    self.assertNotIn("maxClockHzByOpcode", facts)
                else:
                    self.assertFalse(facts["dieSelection"]["required"])
                self.assertEqual(record["status"], "fields-reviewed" if model == "F50D2G41LB" else "reviewed")

    def test_esmt_nand_ecc_oob_and_protection_defaults(self):
        for model in ("F50L1G41LB", "F50D1G41LB", "F50L2G41LB", "F50D2G41LB", "F50L2G41XA", "F50D2G41XA"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                values, facts = record["verifiedValues"], record["protocolFacts"]
                lb = model.endswith("LB")
                self.assertEqual(chip["clockHz"], 0)
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)
                self.assertEqual(facts["partialProgramLimitPerPage"], 4)
                self.assertTrue(facts["singleProgramPerEccProtectedUserArea"])
                self.assertTrue(facts["eccParityWritesProhibitedWhenEnabled"])
                self.assertEqual(facts["protectionPowerUp"], dict(A0Hex="7C", allBlocksProtected=True))
                ecc = values["nandEcc.status"]
                self.assertEqual((ecc["correctableBits"], ecc["statusMask"], ecc["defaultEnabled"]),
                                 (1, "30", True) if lb else (8, "70", True))
                self.assertFalse(ecc["disabledStatusValid"])
                marks = values["nandBadBlockMark"]
                self.assertEqual((marks["pageIndices"], marks["columnAddress"], marks["badIfNotHex"]), ([0, 1], 2048, "FF"))
                self.assertEqual(marks["minimumValidBlocksPerDie"], 1004 if lb else 2008)
                layout = values["nandOob.layout"]
                columns = [column for area in layout for column in range(area["firstColumn"], area["lastColumn"] + 1)]
                self.assertEqual(columns, list(range(2048, 2112 if lb else 2176)))
                state = chip["statusRegisters"]["registers"][2]
                self.assertEqual(state["readCommand"], "0FC0")
                for register in chip["statusRegisters"]["registers"]:
                    for permission in ("readOnlyMask", "editableMask", "oneTimeMask"):
                        self.assertNotIn(permission, register)
                reviewed_state = values["statusRegisters.layout"]["registers"][2]
                self.assertEqual((reviewed_state["readOnlyMask"], reviewed_state["editableMask"]), ("FF", "00"))
                self.assertFalse(facts["statusC0WritableBySetFeatures"])
                if not lb:
                    self.assertEqual(ecc["codes"]["101"], "7-8 bits corrected; refresh required")
                    self.assertEqual((facts["rowAddressBitsPerDie"], facts["planes"], facts["blocksPerPlane"]), (17, 2, 1024))
                    self.assertEqual(facts["planeSelection"]["programLoadColumnFieldBit"], 12)
                    self.assertEqual(facts["pageProgramMaxUs"], 600)

    def test_esmt_nand_power_up_conflicts_remain_explicit(self):
        for model in ("F50D2G41LB", "F50L2G41XA", "F50D2G41XA"):
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(len(record["remainingFields"]), 2 if model == "F50D2G41XA" else 1)
                self.assertTrue(record["verification"]["sourceConflicts"])
        lb = self.reviews["F50D2G41LB"]
        self.assertGreater(lb["protocolFacts"]["powerUp"]["thresholdMvAsPrinted"],
                           lb["verifiedValues"]["voltageMv.operatingRange"]["max"])
        unit = self.reviews["F50L2G41XA"]["verification"]["sourceConflicts"][0]
        self.assertEqual((unit["valueAsPrinted"], unit["unitAsPrinted"]), (2.5, "us"))
        timing = self.reviews["F50D2G41XA"]["protocolFacts"]["powerUpTimingAsPrinted"]
        self.assertEqual((timing["automaticInitializationDelayUs"], timing["initializationMaxUsInTimingTable"]), (1250, 2000))
        pulse = self.reviews["F50D2G41XA"]["verification"]["sourceConflicts"][1]
        self.assertGreater((pulse["clockHighMinNsAsPrinted"] + pulse["clockLowMinNsAsPrinted"]) *
                           pulse["maximumClockHzAsPrinted"], 1000000000)

    def test_fmsh_nand_features_geometry_and_timing(self):
        for model, ident, blocks, spare, strength, enabled, address, segment, program_us in (
            ("FM25S01", "A1A1", 1024, 128, 1, True, "B0", 512, 900),
            ("FM25S01A", "A1E4", 1024, 64, 1, True, "B0", 512, 900),
            ("FM25G01B", "A1D1", 1024, 128, 8, False, "B0", 528, 800),
            ("FM25G02", "A1F2", 2048, 64, 4, True, "90", 520, 1000),
            ("FM25G02B", "A1D2", 2048, 128, 8, False, "B0", 528, 800),
            ("FM25G02C", "A192", 2048, 64, 4, True, "90", None, 1400),
            ("FM25LG01B", "A1B1", 1024, 128, 8, False, "B0", 528, 800),
            ("FM25LG02B", "A1B2", 2048, 128, 8, False, "B0", 528, 800),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                values, facts = record["verifiedValues"], record["protocolFacts"]
                self.assertEqual(record["documents"][0]["url"], f"https://eng.fmsh.com/nvm/{model}_ds_eng.pdf")
                self.assertEqual(record["status"], "reviewed" if segment else "fields-reviewed")
                self.assertEqual(chip["idMatch"], [dict(value=ident, mask="FFFF")])
                self.assertEqual(facts["readId"], dict(opcode="9F", addressBytes=0, dummyBytes=1,
                                                       responseHex=ident, responseLength=2))
                self.assertEqual(chip["geometry"], dict(capacityBytes=blocks * 131072, pageBytes=2048))
                self.assertEqual((values["nandGeometry.blocksPerDevice"], values["nandGeometry.oobBytes"]),
                                 (blocks, spare))
                self.assertEqual(values["nandBadBlockMark"]["pageIndices"], [0, 1] if strength == 1 else [0])
                status = chip["statusRegisters"]
                self.assertEqual(status["source"], "Datasheet")
                self.assertEqual([w["command"] for w in status["writeCommands"]], ["1FA0", "1FB0"])
                protection, feature, state = status["registers"]
                self.assertEqual(protection["bits"][6], "BP3" if strength == 1 else "")
                self.assertEqual(state["bits"][6], "" if strength == 1 else "ECCS2")
                self.assertEqual(feature["bits"][4], {1: "ECC_E", 4: "", 8: "ECC_EN"}[strength])
                ecc = values["nandEcc.status"]
                self.assertEqual((ecc["correctableBits"], ecc["defaultEnabled"], ecc["enabledFeatureAddress"],
                                  ecc.get("ratedSegmentBytes")), (strength, enabled, address, segment))
                if address == "90":
                    self.assertEqual(facts["eccFeature"]["readCommand"], "0F90")
                timing = facts["pageProgramMaxUs"]
                self.assertEqual(timing, dict(eccEnabled=program_us, eccDisabled=700) if strength == 8 else program_us)
        conflict = self.reviews["FM25G02C"]["remainingFields"][0]
        for length in ("520", "528"):
            self.assertIn(length, conflict)

    def test_amd_byte_programming_and_speed_grades(self):
        for model in ("Am29F002(N)BB", "Am29F002(N)BT", "Am29F010", "Am29F010A/B", "Am29F016D", "Am29F040",
                      "Am29F040B", "Am29F080", "Am29F080B", "Am29LV001BB", "Am29LV001BT",
                      "Am29LV002BB", "Am29LV002BT", "Am29LV004BB", "Am29LV004BT", "Am29LV008BB",
                      "Am29LV008BT", "Am29LV040B", "Am29LV081B"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                values, facts = record["verifiedValues"], record["protocolFacts"]
                self.assertEqual(chip["geometry"]["pageBytes"], 1)
                self.assertEqual(sum(values["sectorBytesInAddressOrder"]), 1 << facts["addressBits"])
                self.assertEqual(chip["idMatch"][0]["value"], "0100" + values["readId.device"])
                for limits in values.get("voltageOperatingVariantsMv", {}).values():
                    self.assertLessEqual(limits["min"], chip["voltageMv"]["selected"])
                    self.assertLessEqual(chip["voltageMv"]["selected"], limits["max"])
                if model.endswith("BT"):
                    bottom = self.reviews[model[:-1] + "B"]["verifiedValues"]
                    self.assertEqual(values["sectorBytesInAddressOrder"], bottom["sectorBytesInAddressOrder"][::-1])
        self.assertEqual(self.reviews["Am29F010"]["protocolFacts"]["resetSequence"], ["AA", "55", "F0"])
        ab = self.reviews["Am29F010A/B"]
        self.assertEqual({d["model"] for d in ab["documents"]}, {"Am29F010A", "Am29F010B"})
        self.assertEqual(ab["protocolFacts"]["unlockAddresses"], ["555", "2AA"])
        self.assertEqual(self.reviews["Am29F010"]["protocolFacts"]["unlockAddresses"], ["5555", "2AAA"])
        self.assertEqual(self.reviews["Am29LV081B"]["protocolFacts"]["unlockAddresses"], ["XXX", "XXX"])
        self.assertEqual(self.reviews["Am29F040"]["protocolFacts"]["sectorEraseWindowUs"], 80)

    def test_pmc_and_sst_parallel_program_and_erase_units(self):
        for model in ("Pm29F002B", "Pm29F002T", "Pm39LV512", "Pm39LV010", "Pm39LV020", "Pm39LV040",
                      "SST28SF040A", "SST39SF512", "SST39SF010A", "SST39SF020A", "SST39SF040",
                      "SST39VF512", "SST39VF010", "SST39VF020", "SST39VF040", "SST39VF080"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                values, facts = record["verifiedValues"], record["protocolFacts"]
                self.assertEqual(chip["idMatch"][0]["value"], "00".join(facts["identificationBytes"]))
                self.assertEqual(chip["geometry"]["pageBytes"], 1)
                self.assertEqual(chip["geometry"]["capacityBytes"], 1 << facts["addressBits"])
                if model.startswith("Pm29"):
                    sizes = [16384, 8192, 8192, 98304, 131072]
                    self.assertEqual(values["blockBytesInAddressOrder"], sizes if model.endswith("B") else sizes[::-1])
                else:
                    self.assertEqual(values["geometry.eraseSectorBytes"], 256 if model == "SST28SF040A" else 4096)
                block = model in ("Pm39LV010", "Pm39LV020", "Pm39LV040", "SST39VF080")
                self.assertEqual(facts.get("blockEraseBytes"), 65536 if block else None)
        self.assertFalse(self.reviews["SST28SF040A"]["protocolFacts"]["industrialSoftwareChipErase"])
        self.assertEqual(self.reviews["SST39SF512"]["protocolFacts"]["byteProgramMaxUs"], 30)
        self.assertEqual(self.reviews["SST39VF512"]["protocolFacts"]["readCycleMinNsBySpeedGrade"], [70, 90])

    def test_sst29_parallel_page_write_behavior(self):
        for model in ("SST29EE010", "SST29LE010", "SST29EE020A", "SST29LE020"):
            with self.subTest(model=model):
                geom, record = self.chips[model]["geometry"], self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(geom["pageBytes"], 128)
                self.assertEqual(geom["capacityBytes"], 128 * record["verifiedValues"]["pageCount"])
                self.assertEqual(facts["rowAddress"], "A17:A7" if "020" in model else "A16:A7")
                self.assertEqual(facts["unloadedByteValue"], "FF")
                self.assertFalse(facts["industrialSoftwareChipErase"])

    def test_macronix_parallel_boot_order_and_voltage_grades(self):
        for family, bottom, scope in (
            ("MX29F001", [8, 4, 4, 8, 8, 32, 64], "chip"),
            ("MX29F002(N)", [16, 8, 8, 32, 64, 64, 64], "sector"),
            ("MX29F022(N)", [16, 8, 8, 32, 64, 64, 64], "chip"),
        ):
            for end in ("B", "T"):
                model = family + end
                chip, facts = self.chips[model], self.reviews[model]["protocolFacts"]
                sizes = [n * 1024 for n in bottom]
                self.assertEqual(facts["sectorBytesLowToHigh"], sizes if end == "B" else sizes[::-1])
                self.assertEqual(chip["voltageMv"]["selected"], 5000)
                self.assertEqual(facts["protection"]["scope"], scope)
                self.assertEqual(facts["protection"]["unprotectScope"], "chip")
                if "(N)" in family:
                    self.assertFalse(facts["resetPinByModel"][model.replace("(N)", "N")])
                for rev in facts["revisionDetails"].values():
                    if "55" in rev["byGrade"]:
                        self.assertEqual(rev["byGrade"]["55"]["supplyMv"], [4750, 5250])
                if family == "MX29F022(N)":
                    old, new = (facts["revisionDetails"][key] for key in ("0.6", "1.1"))
                    self.assertNotIn("55", old["byGrade"])
                    self.assertNotIn("byteProgramMaxUs", old)
                    self.assertEqual((old["nextEraseAddressWithinUs"], old["tBalMinUs"]), (30000, 80))
                    self.assertEqual((new["nextEraseAddressWithinUs"], new["tBalMinUs"]), (30, 100))
        f = self.reviews["MX29F040"]["protocolFacts"]["revisionDetails"]["1.6"]
        lv = self.reviews["MX29LV040"]["protocolFacts"]["revisionDetails"]["1.3"]
        self.assertEqual(f["byGrade"]["55"]["supplyMv"], [4500, 5500])
        self.assertEqual(lv["byGrade"]["55R"]["supplyMv"], [3135, 3465])
        self.assertEqual(self.chips["MX29LV040"]["voltageMv"]["selected"], 3300)
        self.assertEqual((f["sectorEraseMaxMs"], lv["sectorEraseMaxMs"]), (10400, 15000))

    def test_macronix_gl_cfi_geometry_and_overlapping_id(self):
        for model, capacity, exponent, regions in (
            ("MX29GL320EH/L", 4194304, "16", 1), ("MX29GL640EB", 8388608, "17", 2),
        ):
            chip, facts = self.chips[model], self.reviews[model]["protocolFacts"]
            self.assertEqual(chip["idMatch"], [dict(value="C27E1000", mask="FFFFFFFF")])
            self.assertFalse(facts["sharedIdentification"]["unique"])
            self.assertEqual(facts["cfi"]["sizeExponentHex"], exponent)
            self.assertEqual(facts["cfi"]["sizeByteOffset"], "4E")
            self.assertEqual(facts["cfi"]["sizeWordOffset"], "27")
            self.assertEqual(len(facts["eraseRegionsLowToHigh"]), regions)
            self.assertEqual(chip["geometry"]["capacityBytes"], capacity)

    def test_macronix_gl_program_limits_and_hardware_protection(self):
        for size in (320, 640):
            for suffix in ("B", "T", "H/L"):
                model = f"MX29GL{size}E{suffix}"
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                capacity = chip["geometry"]["capacityBytes"]
                self.assertEqual(sum(r["count"] * r["bytes"] for r in facts["eraseRegionsLowToHigh"]), capacity)
                self.assertEqual((facts["readPageBytes"], facts["writeBufferBytes"]), (16, 32))
                for part, option in facts["byOrderingOption"].items():
                    lock = option["wpLow"]
                    self.assertEqual(lock["sectorCount"], 2 if suffix in ("T", "B") else 1)
                    self.assertEqual(lock["lastByte"] - lock["firstByte"] + 1, 65536 if suffix == "H/L" else 16384)
                    if part.endswith(("T", "H")):
                        self.assertEqual(lock["lastByte"], capacity - 1)
                    else:
                        self.assertEqual(lock["firstByte"], 0)
                limits = facts["revisionLimits"]
                if size == 320:
                    self.assertNotIn("maxBufferUs", limits["1.0"])
                    self.assertEqual(limits["1.0"]["maxSectorEraseMs"], 5000)
                    self.assertEqual(limits["1.5"]["maxSectorEraseMs"], 3500)
                    self.assertEqual(limits["1.5"]["maxBufferUs"], 400)
                else:
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertEqual(limits["1.9"]["maxChipEraseMs"], 150000)
        facts = self.reviews["MX29GL128F"]["protocolFacts"]
        self.assertEqual(facts["writeBufferBytes"], 64)
        self.assertEqual(facts["byOrderingOption"]["MX29GL128FH"]["ioSupply"], "VCC")
        self.assertEqual(facts["byOrderingOption"]["MX29GL128FD"]["ioSupply"], "1650 mV to VCC")

    def test_atmel_parallel_sector_load_and_speed_grades(self):
        for model, size, sectors in (("AT29C512", 128, 512), ("AT29C010A", 128, 1024),
                                     ("AT29C020", 256, 1024), ("AT29C040A", 256, 2048)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(chip["geometry"], dict(capacityBytes=size * sectors, pageBytes=size))
                self.assertEqual((facts["sectorBytes"], facts["sectorCount"]), (size, sectors))
                self.assertTrue(facts["fullSectorLoadRequired"])
                self.assertEqual((facts["writeCycleMaxMs"], facts["byteLoadCycleMaxUs"]), (10, 150))
                grades = facts["orderingAndReadTiming"]["bySpeedCode"]
                if size == 128:
                    self.assertEqual(grades["70"]["supplyMv"], [4750, 5250])
                    self.assertEqual(chip["voltageMv"]["selected"], 5000)
                for grade in grades.values():
                    low, high = grade["supplyMv"]
                    self.assertTrue(low <= chip["voltageMv"]["selected"] <= high)
        record = self.reviews["AT29C020"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertNotIn("tOeMaxNs", record["protocolFacts"]["orderingAndReadTiming"]["bySpeedCode"]["70"])
        self.assertIn(8, record["documents"][1]["pages"])

    def test_atmel_parallel_byte_program_and_boot_lock_addresses(self):
        for model, device, boot, lock in (
            ("AT49(H)F010", "17", 0, "00002"), ("AT49BV512", "03", 0, "00002"),
            ("AT49F002(N)", "07", 0, "00002"), ("AT49F002(N)T", "08", 0x3C000, "3C002"),
            ("AT49F020", "0B", 0, "00002"), ("AT49F040", "13", 0, "00002"),
            ("AT49F080", "23", 0, "00002"), ("AT49F080T", "27", 0xFC000, "00002"),
        ):
            with self.subTest(model=model):
                chip, facts = self.chips[model], self.reviews[model]["protocolFacts"]
                self.assertEqual(chip["idMatch"], [dict(value="1F00" + device, mask="FFFFFF")])
                self.assertEqual(chip["geometry"]["pageBytes"], 1)
                self.assertEqual(facts["byteProgram"], ["5555:AA", "2AAA:55", "5555:A0", "address:data"])
                self.assertEqual(facts["eraseMaxMs"], 10000)
                self.assertEqual(facts["bootBlock"]["start"], boot)
                self.assertEqual(facts["bootBlock"]["lockStatusAddress"], lock)
                if model == "AT49BV512":
                    self.assertEqual(facts["byteProgramTypicalUs"], 30)
                    self.assertNotIn("byteProgramMaxUs", facts)
                else:
                    self.assertEqual(facts["byteProgramMaxUs"], 50)
                if "(N)" in model:
                    self.assertEqual(facts["sectorEraseEffect"]["main1"], ["parameter1", "parameter2", "main1"])
                    self.assertFalse(facts["resetPinByModel"][model.replace("(N)", "N")])
                else:
                    self.assertNotIn("sectorErase", facts)

    def test_parallel_ids_and_boot_sector_ordering(self):
        self.assertEqual(self.reviews["AT29C512"]["verifiedValues"]["idMatch"]["value"][0]["value"], "1F005D")
        values = self.reviews["A29002T"]["verifiedValues"]
        self.assertEqual(values["documentedIdentification"]["device"], "8C")
        self.assertEqual(values["sectorBytesInAddressOrder"], [65536, 65536, 65536, 32768, 8192, 8192, 16384])
        candidate = self.reviews["A29002B"]["candidateModelFacts"]["A29002U"]
        self.assertFalse(candidate["appliedToCatalog"])
        self.assertEqual(candidate["facts"]["documentedIdentification"]["device"], "0D")

    def test_w25p32_single_status_byte(self):
        chip = self.chips["W25P32"]
        self.assertEqual(chip["idMatch"], [dict(value="EF2016", mask="FFFFFF")])
        self.assertEqual(chip["geometry"], dict(capacityBytes=4194304, pageBytes=256))
        values = self.reviews["W25P32"]["verifiedValues"]
        self.assertEqual(values["voltageOperatingRangeMv"], dict(min=2700, max=3600))
        status = chip["statusRegisters"]
        register, = status["registers"]
        self.assertEqual((register["readCommand"], register["readLength"]), ("05", 1))
        self.assertEqual(register["bits"], ["BUSY", "WEL", "BP0", "BP1", "BP2", "", "", "SRP"])
        self.assertEqual(register["editableMask"], "1C")
        self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])

    def test_winbond_legacy_commands_and_ew_lock_bits(self):
        for model, response in (("W25P10", "EF10"), ("W25P20", "EF11"), ("W25P40", "EF12")):
            chip, record = self.chips[model], self.reviews[model]
            self.assertEqual(record["status"], "reviewed")
            self.assertEqual(chip["idMatch"], [])
            self.assertEqual(chip["statusRegisters"]["protocol"], "datasheet-only")
            facts = record["protocolFacts"]
            self.assertEqual((facts["readIdCommand"], facts["readIdDummyBytes"], facts["readIdAddressByte"],
                              facts["readIdResponse"]), ("90", 2, "00", response))
        p32 = self.reviews["W25P32"]["protocolFacts"]
        self.assertEqual(p32["programParameterPageCommand"], "52")
        self.assertEqual(p32["eraseCommands"], ["D8", "C7"])
        self.assertNotIn("52", self.reviews["W25X10V"]["protocolFacts"]["eraseCommands"])
        for model, limit in (("W25X10L", 20000000), ("W25X05CL", 33000000)):
            self.assertEqual(self.reviews[model]["protocolFacts"]["read03hClockHzFullRange"], limit)
        for suffix in ("", "_1.8V"):
            for size in (10, 20, 40, 80):
                model = f"W25Q{size}EW{suffix}"
                sr2 = self.chips[model]["statusRegisters"]["registers"][1]
                self.assertEqual((sr2["bits"][2], sr2["oneTimeMask"], sr2["readOnlyMask"], sr2["editableMask"]),
                                 ("LB0 (OTP)", "3C", "83", "40") if size == 80 else ("", "38", "87", "40"))
                self.assertEqual(self.reviews[model]["status"], "reviewed" if size == 80 else "fields-reviewed")
        for model in ("W25Q20", "W25Q40", "W25Q40.V", "W25Q20_1.8V", "W25Q40_1.8V", "W25Q80_1.8V"):
            status = self.chips[model]["statusRegisters"]
            self.assertEqual([reg["readCommand"] for reg in status["registers"]], ["05", "35"])
            self.assertEqual(status["writeCommands"], [])
            self.assertEqual(self.reviews[model]["status"], "fields-reviewed")

    def test_winbond_dtr_identification_and_registers(self):
        for model, code in (("W25Q32JV-xM", "EF7016"), ("W25Q32JV_M", "EF7016"),
                            ("W25Q64JV-xM", "EF7017"), ("W25Q64JV-.M", "EF7017"),
                            ("W25Q128JW-xM", "EF8018"), ("W25Q512JV-xM", "EF7020"),
                            ("W25Q512JV_M", "EF7020")):
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                self.assertEqual(chip["idMatch"], [dict(value=code, mask="FFFFFF")])
                status = chip["statusRegisters"]
                self.assertEqual(status["source"], "Datasheet")
                sr1, sr2, sr3 = status["registers"]
                self.assertEqual(sr1["bits"][7], "SRP")
                self.assertEqual(sr2["bits"][:3], ["SRL", "QE", ""])
                self.assertEqual(sr2["oneTimeMask"], "38")
                self.assertEqual(sr3["bits"][7], "HOLD/RST")
                if code == "EF7020":
                    self.assertEqual(sr1["bits"][5:7], ["BP3", "TB"])
                    self.assertEqual(sr1["editableMask"], "3C")
                    self.assertEqual(sr3["bits"][:2], ["ADS", "ADP"])
                    self.assertEqual(review["protocolFacts"]["fourByteAddressCommands"]["read"], "13")
                else:
                    self.assertEqual(sr1["bits"][5:7], ["TB", "SEC"])
                    self.assertEqual(sr1["editableMask"], "1C")
        for model in ("W25Q128JW", "W25Q128JW-xM", "W25Q128.JW.DTR"):
            self.assertEqual(self.reviews[model]["verifiedValues"]["voltageMv.operatingRange"],
                             dict(min=1700, max=1950))
        self.assertEqual(self.chips["W25Q128.W"]["voltageMv"]["selected"], 1800)
        for model in ("W25Q01JV", "W25Q01JV-xM", "W25Q01JV-iM"):
            self.assertEqual(self.reviews[model]["protocolFacts"]["dieCount"], 2)
            self.assertEqual(self.chips[model]["statusRegisters"]["writeCommands"], [])
            self.assertTrue(all(r["readOnlyMask"] == "FF" for r in self.chips[model]["statusRegisters"]["registers"]))

    def test_winbond_identification_and_register_revisions(self):
        for model, chip in self.chips.items():
            record = self.reviews[model]
            if chip["manufacturer"].upper() != "WINBOND" or record["status"] != "reviewed":
                continue
            with self.subTest(model=model):
                values, facts = record["verifiedValues"], record["protocolFacts"]
                if model in ("W25P10", "W25P20", "W25P40"):
                    self.assertEqual(values["readId.legacyBytes"], facts["readIdResponse"])
                    continue
                code = values["idMatch.value"]
                self.assertEqual(chip["idMatch"], [dict(value=code, mask="F" * len(code))])
                if chip["bus"] not in ("SPI_NOR", "SPI_NAND"):
                    manufacturer, *device = facts["identificationBytes"]
                    self.assertEqual(code, manufacturer + ("00" if len(device) == 1 else "") + "".join(device))
                    continue
                nand = chip["bus"] == "SPI_NAND"
                self.assertEqual((facts["readIdCommand"], facts["readIdDummyBytes"]), ("9F", int(nand)))
                limit = "continuousReadMaxClockHz" if nand else "read03hClockHzFullRange"
                self.assertLessEqual(chip["clockHz"], facts[limit])
                status = chip["statusRegisters"]
                layout = values["statusRegisters.layout"]
                self.assertEqual(layout["writeCommands"], status["writeCommands"])
                self.assertEqual([
                    {key: reg[key] for key in ("index", "name", "readCommand", "bits")}
                    for reg in layout["registers"]], [
                    {key: reg[key] for key in ("index", "name", "readCommand", "bits")}
                    for reg in status["registers"]])
        for model in ("W25Q128JV", "W25Q128JV-IQ", "W25Q256JV", "W25Q256JV_Q"):
            sr1 = self.chips[model]["statusRegisters"]["registers"][0]
            self.assertEqual(sr1["bits"][7], "")
            self.assertTrue(int(sr1["readOnlyMask"], 16) & 0x80)
        for model in ("W25Q128JV-IM", "W25Q256JV_M"):
            self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][7], "SRP")

    def test_w25q16_status_registers_match_exact_datasheets(self):
        for model in ("W25Q16", "W25Q16.V"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "reviewed")
                document, = record["documents"]
                if model == "W25Q16":
                    self.assertEqual(document["pages"]["statusRegisters"], [14, 22, 23])
                else:
                    pages = document["pages"]
                    self.assertTrue({14, 20, 21}.issubset(
                        set(pages["statusRegisters.SR1"] + pages["statusRegisters.SR2"])))
                status = chip["statusRegisters"]
                self.assertEqual(status["source"], "Datasheet")
                self.assertEqual(status["regtype"], 2)
                self.assertEqual([register["readCommand"] for register in status["registers"]], ["05", "35"])
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
                self.assertEqual(status["registers"][0]["bits"],
                                 ["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "SEC", "SRP0"])
                self.assertEqual(status["registers"][1]["bits"], ["SRP1", "QE", "", "", "", "", "", ""])
                self.assertEqual([register["readOnlyMask"] for register in status["registers"]], ["E3", "FF"])
                self.assertEqual([register["editableMask"] for register in status["registers"]], ["1C", "00"])
                self.assertEqual([register["oneTimeMask"] for register in status["registers"]], ["00", "00"])
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"]["writeCommands"],
                                 [dict(command="01", registers=[0, 1])])
                self.assertFalse(any("SR3" in field or "15h" in field for field in record["remainingFields"]))

        record = self.reviews["W25Q16.V"]
        document, = record["documents"]
        self.assertEqual(document["path"], "datasheets/winbond/W25Q16V.pdf")
        self.assertEqual(document["version"], "Revision D, August 20, 2009")
        self.assertEqual(document["pageCount"], 60)
        self.assertEqual(record["verifiedValues"]["idMatch.value"], "EF4015")
        self.assertEqual(record["verifiedValues"]["voltageMv.operatingRange"], {"min": 2700, "max": 3600})

    def test_macronix_nor_exact_datasheets(self):
        expected = {
            "MX25U2032E_1.8V": (262144, "C22532", ["WIP", "WEL", "BP0", "BP1", "BP2", "", "QE", "SRWD"], "0C"),
            "MX25U2033E_1.8V": (262144, "C22532", ["WIP", "WEL", "BP0", "BP1", "BP2", "", "QE", "SRWD"], "0C"),
            "MX25U3235E_1.8V": (4194304, "C22536", ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "QE", "SRWD"], "0C"),
            "MX25U4035_1.8V": (524288, "C22533", ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "QE", "SRWD"], "0C"),
            "MX66U51235F_1.8V": (67108864, "C2253A", ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "QE", "SRWD"], "0C"),
            "MX25L3205D/MX25L3208D": (4194304, "C22016", ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "CP", "SRWD"], "3C"),
        }
        for model, (capacity, identifier, bits, editable_mask) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual(record["status"], "fields-reviewed" if "/" in model else "reviewed")
                self.assertEqual(chip["geometry"]["capacityBytes"], capacity)
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(status["registers"][0]["bits"], bits)
                self.assertEqual(status["registers"][0]["editableMask"], editable_mask)
                self.assertEqual(status["registers"][0]["readCommand"], "05")
                self.assertEqual(record["verifiedValues"]["geometry.capacityBytes"], capacity)
                self.assertEqual(record["verifiedValues"]["idMatch.value"], identifier)
                self.assertTrue(record["documents"])
        self.assertEqual(self.chips["MX25U2032E_1.8V"]["voltageMv"]["selected"], 0)
        self.assertEqual(self.chips["MX25L3205D/MX25L3208D"]["voltageMv"]["selected"], 2700)

    def test_macronix_spi_status_writes_follow_documented_data_lengths(self):
        for model in ("MX25L3233F", "MX25L3235E", "MX25L3239E", "MX25L3273F",
                      "MX25L6435E", "MX25L6473E", "MX25L6473F"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                configured = model != "MX25L3273F"
                self.assertEqual(status["protocol"], "catalog-status-v1" if configured else "datasheet-only")
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])] if configured else [])
                self.assertEqual(status["registers"][0]["editableMask"], "3C" if configured else "00")
                self.assertEqual(self.reviews[model]["protocolFacts"]["wrsrDataOrder"], ["SR1", "CR"])
        for model, lengths in (("MX25L6406E", [1]), ("MX25L12835F", [1, 2]), ("MX25R4035F", [1, 2, 3])):
            self.assertEqual(self.reviews[model]["protocolFacts"]["verifiedWrsrDataByteCounts"], lengths)
        for chip, record in zip(self.catalog["chips"], self.review["chips"]):
            facts = record.get("protocolFacts", {})
            if "verifiedWrsrDataByteCounts" not in facts:
                continue
            with self.subTest(model=chip["model"]):
                self.assertEqual(chip["idMatch"], [dict(value="".join(facts["identificationBytes"]), mask="FFFFFF")])
                self.assertLessEqual(chip["clockHz"], facts["normalArrayReadClockLimitHz"])
                status = chip["statusRegisters"]
                self.assertEqual([reg["readCommand"] for reg in status["registers"]], facts["statusReadCommands"])
                for write in status["writeCommands"]:
                    self.assertEqual(write["command"], facts["writeStatusCommand"])
                    self.assertIn(len(write["registers"]), facts["verifiedWrsrDataByteCounts"])
                    self.assertEqual(write["registers"], list(range(facts["catalogWrsrBytes"])))

    def test_fram_classification_status_and_voltage(self):
        for model in ("FM25640", "FM25040", "FM25C160", "FM25CL64", "FM25L16", "FM25L512", "FM25W256"):
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["bus"], "SPI_FRAM")
                self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"][0], "")
                self.assertEqual(chip["statusRegisters"]["regtype"], 0)
                self.assertNotIn("profile", chip)
        for model in ("FM24CL04", "FM24CL16", "FM24CL32", "FM24CL64", "FM24C04A", "FM24C16A",
                      "FM24W256", "FM24V01", "FM24V02", "FM24V05", "FM24V10"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["bus"], "I2C_FRAM")
                self.assertNotIn("i2cRead", chip)
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(chip["geometry"]["pageBytes"], 1)
                facts = record["protocolFacts"]
                capacity = chip["geometry"]["capacityBytes"]
                self.assertEqual(1 << (facts["wordAddressBits"] + facts["bankAddressBits"]), capacity)
                self.assertEqual(facts["wpHighProtectedBytes"], capacity)
                self.assertEqual(facts["maxClockHz"], 3400000 if model.startswith("FM24V") else 1000000)
                self.assertFalse(facts["writeDelayRequired"])
        self.assertEqual(self.reviews["FM24V10"]["protocolFacts"]["controlByteBits"], "1010 A2 A1 A16 R/W")
        for model in ("S-34C04A", "FM24CL04", "FM24CL16", "FM24CL32", "FM24CL64"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["voltageMv"]["selected"], 3300)

    def test_fm25160_addressing_by_catalog_key(self):
        entries = {chip["key"]: (chip, record) for chip, record in
                   zip(self.catalog["chips"], self.review["chips"]) if chip["model"] == "FM25160"}
        self.assertEqual(set(entries), {"spi-fram-fm25160", "spi-eeprom-fm25160"})
        for key, vendor, bus, page, length in (
            ("spi-fram-fm25160", "RAMTRON", "SPI_FRAM", 1, 1),
            ("spi-eeprom-fm25160", "Fudan", "SPI_EEPROM", 32, 2),
        ):
            chip, record = entries[key]
            self.assertEqual((chip["manufacturer"], chip["bus"]), (vendor, bus))
            self.assertEqual(chip["geometry"], dict(capacityBytes=2048, pageBytes=page))
            self.assertEqual(record["status"], "reviewed")
            self.assertEqual(record["protocolFacts"]["addressBytes"], length)
        facts = entries["spi-fram-fm25160"][1]["protocolFacts"]
        self.assertEqual((facts["readCommandPattern"], facts["writeCommandPattern"]), ("00AAA011", "00AAA010"))
        self.assertEqual(facts["opcodeAddressBits"],
                         [dict(memoryAddressBit=i + 8, commandBit=i + 3) for i in range(3)])
        for protocol in (facts, self.reviews["FM25040"]["protocolFacts"]):
            self.assertEqual(protocol["spiModes"], [0])
            self.assertEqual(protocol["maxClockHz"], 2100000)

    def test_read_only_status_and_rom_commands(self):
        for model in ("M45PE10", "M45PE20", "M45PE40", "M45PE80", "M45PE16"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all(register["editableMask"] == "00" for register in status["registers"]))
                facts = self.reviews[model]["protocolFacts"]
                self.assertEqual(facts["hardwareProtection"]["lengthBytes"], 256 * 256)
                self.assertEqual(facts["pageEraseCommand"], "DB")
                self.assertNotIn("bulkEraseCommand", facts)
                self.assertNotIn("writeStatusCommand", facts)
        for model in ("MX23L12854", "MX23L6454", "MX23L3254", "MX23L1654"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["bus"], "SPI_ROM")
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 0)
                self.assertNotIn("statusRegisters", self.chips[model])
                self.assertEqual(self.reviews[model]["status"], "reviewed")
                facts = self.reviews[model]["protocolFacts"]
                self.assertFalse(facts["writable"])
                self.assertEqual(facts["fastReadDummyBytes"], 1)
                self.assertEqual(facts["readId"]["responseHex"], self.chips[model]["idMatch"][0]["value"])
        status = self.chips["EN25Q64"]["statusRegisters"]
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "09"])
        self.assertEqual(status["registers"][1]["editableMask"], "00")

    def test_amic_boot_sectors_and_continuation_byte(self):
        for density, bottom, top in (("05", "10", "20"), ("10", "11", "21"), ("20", "12", "22"),
                                     ("40", "13", "13"), ("16", "15", "25")):
            family = f"A25L{density}P"
            for suffix, end, code in (("T", "top", top), ("U", "bottom", bottom)):
                model = family + suffix
                with self.subTest(model=model):
                    ident = dict(value="7F3720" + code, mask="FFFFFFFF")
                    self.assertEqual(self.chips[model]["idMatch"], [ident])
                    self.assertIn(ident, self.chips[family]["idMatch"])
                    facts = self.reviews[model]["protocolFacts"]
                    self.assertEqual(facts["bootEnd"], end)
                    self.assertEqual(facts["sectorEraseCommand"], "D8")
                    sectors = facts["uniform64KiBSectors"] * 64 + sum(facts["bootSectorSizesKiBFromArrayEdge"])
                    self.assertEqual(sectors * 1024, self.chips[model]["geometry"]["capacityBytes"])
        self.assertEqual([x["value"] for x in self.chips["A25L80P"]["idMatch"]], ["7F372014", "7F370213"])
        for suffix in ("T", "U"):
            self.assertEqual(self.reviews["A25L80P" + suffix]["status"], "pending")

    def test_amic_uniform_erase_and_status_variants(self):
        sr = self.chips["A25L040"]["statusRegisters"]["registers"][0]
        self.assertEqual(sr["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "", "", "SRWD"])
        self.assertEqual(sr["editableMask"], "1C")
        for model in ("A25L032", "A25LQ16", "A25LQ32A", "A25LQ64"):
            erase = self.reviews[model]["verifiedValues"]["eraseBytesByCommand"]
            self.assertEqual(erase["52"], 32768 if model == "A25LQ64" else 65536)
        model = "A25LQ032/A25LQ32A"
        bits = self.reviews[model]["modelVariantFields"]["statusBitsLowFirstByModel"]
        self.assertEqual((bits["A25LQ032"][1][7], bits["A25LQ32A"][1][7]), ("", "SUS"))
        self.assertEqual(self.chips[model]["statusRegisters"]["writeCommands"], [])

    def test_sqi_only_status_and_revision_specific_registers(self):
        for model in ("SST26VF016", "SST26VF032", "SST26WF032"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual(status["registers"][0]["bits"][7], "BUSY")
                self.assertEqual(status["registers"][0]["readOnlyMask"], "FF")
        self.assertEqual(self.chips["SST26WF032"]["idMatch"][0]["value"], "BF2622")
        self.assertEqual(self.chips["SST25VF040B.REMS"]["idMatch"], [])
        status = self.chips["SST25VF020B"]["statusRegisters"]
        self.assertEqual(status["registers"][1]["bits"][2:4], ["TSP", "BSP"])
        self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
        status = self.chips["A25LQ64"]["statusRegisters"]
        self.assertEqual(status["registers"][1]["readCommand"], "2B")
        self.assertEqual(status["registers"][1]["editableMask"], "00")

    def test_cat25_and_fm93_status_and_write_units(self):
        for suffix in ("03", "05", "09", "17"):
            with self.subTest(suffix=suffix):
                model = "CAT25C" + suffix
                variants = self.reviews[model]["verifiedValues"]["statusRevisionVariants"]["value"]
                self.assertEqual(variants["25068-00_Feb1998"], ["IDL0", "IDL1", "IDL2", "", "", "", "", ""])
                self.assertEqual(variants["1017_RevJ_2004"], ["RDY", "WEL", "BP0", "BP1", "BP2", "", "", "WPEN"])
                self.assertNotIn("statusBitsLowFirst", self.reviews[model]["reviewedFields"])
                self.assertNotEqual(self.chips[model]["statusRegisters"]["source"], "Datasheet")
        for model in ("CAT25128", "CAT25256"):
            with self.subTest(model=model):
                bits = self.chips[model]["statusRegisters"]["registers"][0]["bits"]
                self.assertEqual((bits[4], bits[6]), ("", ""))
        self.assertEqual(self.chips["CAT25C65"]["statusRegisters"]["registers"][0]["bits"][4], "BP2")
        self.assertEqual(self.chips["CAT25C32"]["geometry"]["pageBytes"], 32)
        self.assertEqual(self.reviews["CAT25C32"]["verifiedValues"]["physicalPageBytes"]["value"], 64)
        variants = self.reviews["CAT25C33"]["protocolFacts"]["variants"]
        self.assertEqual([(v["physicalPageBytes"], v["bit0"]) for v in variants], [(32, "IDL0"), (64, "RDY")])
        self.assertEqual(self.reviews["CAT25C33"]["status"], "fields-reviewed")
        for model, page in (("FM93C56A@8", 1), ("FM93C56A@16", 2)):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], page)
        self.assertEqual(self.chips["FM93C46"]["voltageMv"]["selected"], 5000)
        self.assertEqual(self.chips["FM93C56"]["geometry"]["pageBytes"], 2)
        status = self.chips["EN25QH64A"]["statusRegisters"]
        self.assertEqual([(r["name"], r["readCommand"]) for r in status["registers"]], [("SR1", "05"), ("SR3", "95")])
        self.assertEqual(status["registers"][1]["editableMask"], "00")

    def test_cypress_intel_geometry_and_revision_specific_transactions(self):
        chip = self.chips["28F008S3/S5/SC"]
        self.assertEqual(chip["geometry"]["capacityBytes"], 1048576)
        self.assertEqual(chip["idMatch"], [dict(value="8900A6", mask="FFFFFF")])
        for model in ("S25FL256S Large Sectors", "S25FL256S Small Sectors"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["capacityBytes"], 33554432)
                self.assertEqual(self.chips[model]["voltageMv"]["selected"], 3300)
        for model in ("S25FL128S_UL Uniform 128 kB Sectors", "S25FL128S_US Uniform 64 kB Sectors"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["voltageMv"]["selected"], 3300)
                self.assertEqual(len(self.chips[model]["idMatch"][0]["value"]), 10)
        status = self.chips["S25FL116K"]["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual([reg["readCommand"] for reg in status["registers"]], ["05", "35", "33"])
        documented = self.reviews["S25FL116K"]["verifiedValues"]["statusRegisters.layout"]
        self.assertEqual(documented["registers"][2]["readCommand"], "33")
        self.assertEqual(self.chips["S25FL127S-256kB"]["statusRegisters"]["registers"][1]["bits"][2], "")
        for model in ("S25FL032A/P", "S25FL064A/P", "S25FL116K/S25FL216K"):
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertNotIn("statusRegisters.layout", record["reviewedFields"])
                self.assertEqual(len(record["modelDocuments"]), 2)
                self.assertEqual(len(record["documents"]), 3 if model == "S25FL116K/S25FL216K" else 2)

    def test_xicor_spi_eeprom_registers_and_addressing(self):
        for number in (20, 21, 40, 41, 43, 45, 128, 160, 170, 320, 330, 640, 642, 650):
            model = f"X25{number:03}"
            with self.subTest(model=model):
                chip = self.chips[model]
                record = self.reviews[model]
                watchdog = number in (43, 45)
                self.assertEqual(chip["manufacturer"], "XICOR" if watchdog else "ICMIC")
                status = chip["statusRegisters"]
                self.assertEqual(status["source"], "Datasheet")
                self.assertEqual(status["model"], model)
                register, = status["registers"]
                lock = "BL" if watchdog or number in (170, 330, 650) else "BP"
                bits = ["WIP", "WEL", lock + "0", lock + "1", "", "", "", ""]
                if watchdog:
                    bits[4:6] = ["WD0", "WD1"]
                elif number >= 128:
                    bits[7] = "WPEN"
                self.assertEqual(register["bits"], bits)
                self.assertEqual(register["readCommand"], "05")
                self.assertEqual(status["writeCommands"], [{"command": "01", "registers": [0]}])
                self.assertEqual(record["verifiedValues"]["statusBitsLowFirst"]["value"], [bits])
                facts = record["protocolFacts"]
                self.assertEqual(facts["addressBytes"], 1 if number < 128 else 2)
                opcode_bit = {"memoryAddressBit": 8, "commandBit": 3} if 40 <= number <= 45 else None
                self.assertEqual(facts.get("opcodeAddressBit"), opcode_bit)
                self.assertEqual(facts["sampleEdge"], "falling" if number in (21, 41) else "rising")
                self.assertEqual(facts["maxWriteCycleMs"], 10)
                mhz = 5 if number in (170, 330, 650) else 2 if number in (128, 160, 320, 642) else 1
                self.assertEqual(facts["maxClockHz"], mhz * 1_000_000)
        self.assertIn("IC Microsystems", self.reviews["X25041"]["documents"][1]["version"])

    def test_xicor_address_and_fixed_program_transfer_facts(self):
        for model in ("X24C01", "X24C01_no_addr", "X24C02"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 4)
        self.assertEqual(self.reviews["X24C01"]["protocolFacts"]["i2cControlByte"], "(wordAddress << 1) | readWriteBit")
        self.assertEqual(self.reviews["X24165"]["status"], "fields-reviewed")
        for model in ("X24165", "X24325", "X24645"):
            with self.subTest(model=model):
                self.assertNotIn("i2cRead", self.chips[model])
                self.assertEqual(self.reviews[model]["protocolFacts"]["wordAddressBytes"], 1)
        for model in ("X25F008", "X25F016", "X25F032", "X25F064"):
            with self.subTest(model=model):
                requirement = self.reviews[model]["verifiedValues"]["programTransferRequirement"]["value"]
                self.assertEqual(requirement, dict(bytes=32, exactLengthRequired=True, partialProgrammingGuaranteed=False))
                self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][:4], ["PIP", "PEL", "BL0", "BL1"])

    def test_avr_eeprom_and_isp_register_data(self):
        self.assertEqual(self.chips["ATmega8U2"]["features"]["avr"]["eepromBytes"], 512)
        extended = next(r for r in self.chips["ATmega325"]["features"]["avr"]["registers"] if r["name"] == "ext")
        self.assertEqual(extended["bits"][3:], [""] * 5)
        for model in ("ATmega161", "ATmega163"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["features"]["avr"]["eepromPageBytes"], 1)
        low = next(r for r in self.chips["ATmega161"]["features"]["avr"]["registers"] if r["name"] == "low")
        self.assertEqual(low["bits"][5], "SPIEN")
        self.assertFalse(low["writable"])
        for model in ("AT90S1200", "AT90S2313", "AT90S4414", "AT90S8515"):
            with self.subTest(model=model):
                self.assertNotIn("lock", [r["name"] for r in self.chips[model]["features"]["avr"]["registers"]])
        for model, bits in (
            ("AT90S4433", ["", "LB1", "LB2", "", "", "", "", ""]),
            ("AT90S8535", ["FSTRT", "", "", "", "", "SPIEN", "LB2", "LB1"]),
            ("AT90S2343", ["RCEN", "", "", "", "", "SPIEN", "LB2", "LB1"]),
        ):
            with self.subTest(model=model):
                register = next(r for r in self.chips[model]["features"]["avr"]["registers"] if r["name"] == "lock")
                self.assertEqual(register["bits"], bits)
                self.assertFalse(register["writable"])
        self.assertEqual([r["name"] for r in self.chips["AT90S2343"]["features"]["avr"]["registers"]], ["lock"])
        for model, signature, capacity, host_page, physical_page in (
            ("ATmega8U2", "1E9389", 8192, 32, 128),
            ("ATtiny13", "1E9007", 1024, 16, 32),
            ("ATtiny441", "1E9215", 4096, 8, 16),
            ("ATmega328", "1E9514", 32768, 64, 128),
        ):
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["idMatch"], [dict(value=signature, mask="FFFFFF")])
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=host_page))
                self.assertEqual(self.reviews[model]["verifiedValues"]["physicalFlashPageBytes"], physical_page)

    def test_efst_upper_boot_byte_program_and_autoselect(self):
        chip = self.chips["F49B002UA"]
        row = self.reviews["F49B002UA"]
        self.assertEqual(chip["manufacturer"], "EFST")
        self.assertEqual(chip["geometry"], dict(capacityBytes=262144, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="8C0000", mask="FFFFFF")])
        self.assertEqual(row["protocolFacts"]["identificationBytes"], ["8C", "00"])
        self.assertEqual(row["verifiedValues"]["sectorBytesInAddressOrder"],
                         [131072, 98304, 8192, 8192, 16384])
        self.assertEqual(row["protocolFacts"]["byteProgramMaxUs"], 200)

    def test_esmt_small_pa_protection_and_immediate_status_write(self):
        for model, identifier, vmin, vmax, dual_mhz, blocks in (
            ("F25L01PA", "8C3011", 2700, 3600, 86, [0, 1, 2, 2, 0, 1, 2, 2]),
            ("F25L02PA", "8C3012", 2700, 3600, 100, [0, 1, 2, 4, None, None, 3, 4]),
            ("F25L04PA", "8C3013", 2300, 3600, 100, [0, 1, 2, 4, 8, 6, 7, 8]),
            ("F25S04PA", "8C3013", 2300, 3300, 100, [0, 1, 2, 4, 8, 8, 8, 8]),
        ):
            with self.subTest(model=model):
                chip, row = self.chips[model], self.reviews[model]
                facts = row["protocolFacts"]
                self.assertEqual(chip["geometry"], dict(capacityBytes=blocks[7] * 65536, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(row["verifiedValues"]["voltageMv.operatingRange"], dict(min=vmin, max=vmax))
                self.assertEqual(facts["dualOutputMaxHz"], dual_mhz * 1000000)
                self.assertEqual(facts["protection"]["protectedBlockCountByBP"], blocks)
                self.assertEqual(facts["statusWriteImmediateSequence"], ["06", "01"])
                status = chip["statusRegisters"]
                self.assertEqual(status["registers"][0]["bits"], ["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "", "BPL"])
                self.assertEqual(status["registers"][0]["editableMask"], "00")
                self.assertEqual(status["writeCommands"], [])

    def test_efst_pa_reference_does_not_establish_p_identity(self):
        for model in ("F25S04P", "F25L08P", "F25L32P"):
            with self.subTest(model=model):
                row = self.reviews[model]
                self.assertEqual(row["referenceModels"], [model + "A"])
                if all(doc.get("model") == model + "A" for doc in row["documents"]):
                    self.assertEqual(row["status"], "pending")
                    self.assertNotIn("idMatch.value", row["reviewedFields"])

    def test_chinese_nor_ids_and_document_only_transactions(self):
        for model, identifier in (("BY25Q80AL", "681014"), ("BY25Q16AL", "681015"),
                                   ("BY25Q256FS", "684919"), ("ZD25Q128", "BABA18")):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["idMatch"], [dict(value=identifier, mask="FFFFFF")])
        for model in ("F25L004A", "F25L008A", "F25L016A"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["manufacturer"], "ESMT")
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 1)
                self.assertNotIn("profile", self.chips[model])
        for model in ("EM25LV512", "EM25LV010"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["manufacturer"], "ELAN")
                self.assertEqual(self.reviews[model]["verifiedValues"]["readId.byCommand"]["90"]["manufacturerBytes"], "7F7F1F")
        for model in ("ZD25Q128", "ZD25D20", "ZD25D40", "FM25F02", "FM25F02(A)"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all(r["readOnlyMask"] == "FF" for r in status["registers"]))
        self.assertEqual(len(self.reviews["ZD25Q128"]["verifiedValues"]["statusRegisters.layout"]["registers"]), 4)

    def test_esmt_legacy_spi_status_writes_and_program_boundaries(self):
        for model, page, identifiers in (
            ("F25L004A", 1, ["8C2013"]),
            ("F25L008A", 1, ["8C2014", "8C2114"]),
            ("F25L016A", 1, ["8C2015"]),
            ("F25L04UA", 1, ["8C8C8C"]),
            ("F25L08PA", 256, ["8C2014"]),
            ("F25L32PA", 256, ["8C2016"]),
        ):
            with self.subTest(model=model):
                chip, row = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual(chip["geometry"]["pageBytes"], page)
                self.assertEqual([match["value"] for match in chip["idMatch"]], identifiers)
                self.assertEqual(status["registers"][0]["bits"],
                                 row["verifiedValues"]["statusRegisters.layout"]["registers"][0]["bits"])
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual(status["registers"][0]["editableMask"], "00")
                self.assertEqual(status["registers"][0]["readOnlyMask"], "FF")
                self.assertIn("immediately", row["verifiedValues"]["statusRegisters.hostWriteRestriction"])
                self.assertEqual(row["status"], "reviewed")
                self.assertEqual(row["remainingFields"], [])
                self.assertEqual(row["protocolFacts"]["powerOnProtection"]["bpValue"],
                                 3 if model == "F25L04UA" else 7)
                self.assertTrue(row["protocolFacts"]["powerOnProtection"]["allArrayProtected"])
                self.assertEqual(row["protocolFacts"]["powerOnProtection"]["bplValue"], 0)

        self.assertEqual(self.chips["F25L004A"]["statusRegisters"]["protocol"], "catalog-status-v1")
        self.assertEqual(self.chips["F25L08PA"]["statusRegisters"]["protocol"], "datasheet-only")
        self.assertIsNone(self.reviews["F25L004A"]["verifiedValues"]["geometry.physicalPageBoundaryBytes"])
        self.assertIsNone(self.reviews["F25L04UA"]["verifiedValues"]["geometry.physicalPageBoundaryBytes"])
        self.assertEqual(self.reviews["F25L008A"]["verifiedValues"]["idMatch.valuesByProtectionOrientation"],
                         {"top": "8C2014", "bottom": "8C2114"})

    def test_esmt_operation_time_units_and_single_byte_programming(self):
        for model, sector_ms, chip_ms, byte_us in (
            ("F25L004A", 200, 30_000, 30),
            ("F25L008A", 120, 30_000, 30),
            ("F25L016A", 200, 30_000, 30),
            ("F25L04UA", 15_000, 50_000, 300),
            ("F25L08PA", 200, 30_000, 30),
            ("F25L32PA", 300, 50_000, 30),
        ):
            with self.subTest(model=model):
                facts = self.reviews[model]["protocolFacts"]
                self.assertEqual(facts["operationTimingMs"]["sectorEraseMax"], sector_ms)
                self.assertEqual(facts["operationTimingMs"]["chipEraseMax"], chip_ms)
                self.assertEqual(facts["byteProgramMaxUs"], byte_us)
                if model in ("F25L08PA", "F25L32PA"):
                    self.assertEqual(facts["operationTimingMs"]["pageProgramMax"], 5)

    def test_esmt_four_bit_protection_and_immediate_status_write(self):
        for model, identifier, block_counts, clock_limit, sector_ms, chip_ms, status_ms in (
            ("F25L16PA", "8C2115", [0, 2, 4, 8, 16, 32, 32, 32, 32, 32, 16, 24, 28, 30, 31, 32],
             50_000_000, 250, 30_000, 15),
            ("F25L08QA", "8C4014", [0, 1, 2, 4, 8, 14, 15, 16, 0, 1, 2, 4, 8, 14, 15, 16],
             33_000_000, 250, 15_000, 15),
            ("F25L32QA", "8C4116", [0, 1, 2, 4, 8, 16, 32, 64, 64, 32, 48, 56, 60, 62, 63, 64],
             50_000_000, 250, 50_000, 15),
            ("F25L64QA", "8C4117", [0, 2, 4, 8, 16, 32, 64, 128, 128, 64, 96, 112, 120, 124, 126, 128],
             50_000_000, 400, 80_000, 40),
        ):
            with self.subTest(model=model):
                chip, row = self.chips[model], self.reviews[model]
                facts, status = row["protocolFacts"], chip["statusRegisters"]
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(chip["geometry"]["pageBytes"], 256)
                self.assertEqual(facts["programPageWrapBytes"], 256)
                self.assertEqual(facts["protection"]["protectedBlockCountByBp"], block_counts)
                for count, block_range in zip(block_counts, facts["protection"]["protectedBlockRangesByBp"]):
                    self.assertEqual(0 if block_range is None else block_range[1] - block_range[0] + 1, count)
                self.assertEqual(facts["maxClockHz"], clock_limit)
                self.assertLessEqual(chip["clockHz"], clock_limit)
                self.assertEqual(facts["maxTimeMs"]["pageProgram"], 5)
                self.assertEqual(facts["maxTimeMs"]["sectorErase"], sector_ms)
                self.assertEqual(facts["maxTimeMs"]["chipErase"], chip_ms)
                self.assertEqual(facts["maxTimeMs"]["writeStatus"], status_ms)
                self.assertEqual(facts["statusWriteImmediateSequence"], ["06", "01"])
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all(reg["editableMask"] == "00" and reg["readOnlyMask"] == "FF"
                                    for reg in status["registers"]))
                self.assertEqual(row["status"], "reviewed")
                self.assertEqual(row["remainingFields"], [])
                self.assertEqual(row["selectionSettings"]["supplyMv"], 0)
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)

    def test_zd25lq128a_datasheet_status_layout(self):
        chip = self.chips["ZD25LQ128A"]
        status = chip["statusRegisters"]
        review = self.reviews["ZD25LQ128A"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=16_777_216, pageBytes=256))
        self.assertEqual(chip["idMatch"], [dict(value="BA4218", mask="FFFFFF")])
        self.assertEqual(chip["voltageMv"]["selected"], 1800)
        self.assertEqual([register["bits"] for register in status["registers"]], [
            ["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "SEC", "SRP0"],
            ["SRP1", "QE", "", "", "", "", "CMP", "SUS"],
        ])
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual([(r["readOnlyMask"], r["editableMask"]) for r in status["registers"]],
                         [("FF", "00"), ("FF", "00")])
        self.assertEqual(review["status"], "fields-reviewed")
        self.assertEqual(review["verifiedValues"]["statusRegisters.additionalWriteCommand"],
                         dict(command="31", registers=[1]))

    def test_shared_geometry_and_revision_limits(self):
        for model, capacity, page in (("AT25SF041x", 524288, 256), ("Pm25LV80", 1048576, 256),
                                      ("GD25B512", 67108864, 256), ("BR24L32", 4096, 32),
                                      ("BR24L64", 8192, 32)):
            self.assertEqual(self.chips[model]["geometry"], dict(capacityBytes=capacity, pageBytes=page))
        self.assertEqual(self.reviews["Pm25LV80"]["verifiedValues"]["identificationWithContinuation"], "7F9D13")
        self.assertEqual(self.reviews["GD25B512"]["verifiedValues"]["jedecId"], "C8471AFF")
        self.assertEqual(self.chips["BM29F040"]["voltageMv"]["selected"], 5000)
        self.assertEqual(self.reviews["SA25F040"]["status"], "pending")

    def test_manufacturer_prefixes_and_density_specific_aliases(self):
        for model in ("MIC24AA024", "MIC24AA025", "MIC24LC024", "MIC24LC025", "MIC24C02C"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"], dict(capacityBytes=256, pageBytes=16))
                self.assertEqual(self.reviews[model]["referenceModels"], [model[3:]])
        for model in ("MIC24AA32", "MIC24LC32"):
            self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 8)
            self.assertEqual(self.reviews[model]["verifiedValues"]["writeCacheBytes"], 64)
        for model, identifier, size in (("IS25WP512", "9D7010", 65536),
                                        ("IS25WP512_1.8V", "9D701A", 67108864),
                                        ("GD25LQ256_1.8V", "C86019", 33554432)):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["idMatch"][0]["value"], identifier)
                self.assertEqual(self.chips[model]["geometry"], dict(capacityBytes=size, pageBytes=256))
        self.assertEqual(self.reviews["GD25LQ256"]["status"], "pending")
        self.assertEqual(self.reviews["IS93C46@8"]["status"], "pending")
        self.assertEqual(self.chips["IS93C66@8"]["geometry"]["pageBytes"], 1)
        self.assertEqual(self.chips["IS93C66@16"]["geometry"]["pageBytes"], 2)

    def test_issi_status_and_id_depend_on_revision(self):
        for model, identifier in (("IS25LQ512", "9D4010"), ("IS25LQ010", "9D4011")):
            with self.subTest(model=model):
                values = self.reviews[model]["verifiedValues"]
                for suffix, bit in (("A", "X"), ("B", "BP3")):
                    variant = values["revisionEvidence"][model + suffix]
                    self.assertEqual(variant["readIdResponseHex"], identifier)
                    self.assertEqual(variant["statusBitsLowFirst"][5], bit)
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(values["statusRegisters.layout"], status)
                self.assertEqual(status["registers"][0]["bits"][5], "")
                self.assertEqual(status["registers"][0]["readCommand"], "05")
                self.assertEqual(status["registers"][0]["editableMask"], "00")
                self.assertEqual(status["writeCommands"], [])
        for model, identifier in (("IS25LQ020", "9D1142"), ("IS25LQ040", "9D1243"),
                                  ("IS25LQ032C", "7F9D46"), ("IS25LQ080", "7F9D44"), ("IS25WQ080", "7F9D54")):
            with self.subTest(model=model):
                row = self.reviews[model]
                self.assertEqual(row["status"], "fields-reviewed")
                self.assertEqual(row["verifiedValues"]["documentedIdentification"]["bytes"], identifier)
                self.assertNotIn("idMatch", row["reviewedFields"])
        options = self.reviews["IS25WP512_1.8V"]["verifiedValues"]["revisionEvidence"]["IS25WP512M"]
        self.assertEqual(options["pageBytesByOption"], {"K": 512, "T": 512})
        self.assertEqual(options["standardPageBytes"], 256)

    def test_issi_nor_normal_read_limits(self):
        for model, mhz in (("IS25WQ040", 33), ("IS25LQ080B", 33), ("IS25LP128", 50),
                           ("IS25WP032_1.8V", 50), ("IS25LP256", 80), ("IS25WP256", 80)):
            with self.subTest(model=model):
                row = self.reviews[model]
                self.assertEqual(row["status"], "reviewed")
                facts = row["protocolFacts"]
                self.assertEqual(facts["readIdResponseHex"], self.chips[model]["idMatch"][0]["value"])
                self.assertEqual(facts["read03hClockHzFullRange"], mhz * 1000000)
                self.assertEqual(facts["statusWriteBytes"], 1)

    def test_microchip_exact_serial_memory_datasheets(self):
        chip = self.chips["25C640"]
        status = chip["statusRegisters"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=8192, pageBytes=32))
        self.assertEqual(status["registers"][0]["bits"], ["WIP", "WEL", "BP0", "BP1", "", "", "", "WPEN"])
        self.assertNotIn("editableMask", status["registers"][0])
        self.assertEqual(self.reviews["25C640"]["verifiedValues"]["voltageMv.selectedValid"], True)

        chip = self.chips["93C06"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=32, pageBytes=2))
        self.assertEqual(self.reviews["93C06"]["verifiedValues"]["memoryOrganization"],
                         dict(wordBits=16, wordCount=16, addressBits=4))

        chip = self.chips["93C46"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=128, pageBytes=0))
        self.assertEqual(self.reviews["93C46"]["verifiedValues"]["memoryOrganization"],
                         dict(wordBits=[8, 16], wordCounts=[128, 64], orgPin=True))
        self.assertEqual(self.chips["_25C640"]["geometry"], self.chips["25C640"]["geometry"])
        self.assertEqual(self.chips["_25C640"]["statusRegisters"]["registers"],
                         self.chips["25C640"]["statusRegisters"]["registers"])
        self.assertEqual(self.chips["_25C640"]["voltageMv"]["selected"], 0)
        self.assertEqual(self.reviews["_25C640"]["status"], "reviewed")

    def test_sanyo_read_only_status_and_two_byte_identification(self):
        for model in ("LE25FW203A", "LE25FW403A"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["registers"][0]["bits"], ["RDY", "WEN", "", "", "", "", "", ""])
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual(status["registers"][0]["editableMask"], "00")
        for base, code in (("LE25FU106B", "1D"), ("LE25FU206", "44"), ("LE25FU406B", "1E")):
            for model in (base, base + "MA"):
                with self.subTest(model=model):
                    record = self.reviews[model]
                    self.assertEqual(record["status"], "reviewed")
                    self.assertTrue(all(base + "MA" in doc["packageModels"] for doc in record["documents"]))
                    ids = record["verifiedValues"]["readId.byCommand"]
                    self.assertEqual(ids["9F"], {"response": "62" + code, "repeats": True})
                    self.assertEqual(ids["AB"], dict(dummyBytes=2, addressBytes=1, firstAtA0Zero="62" + code,
                                                    firstAtA0One=code + "62", repeats=True))
                    self.assertEqual(self.chips[model]["idMatch"], [dict(value="62" + code + "62", mask="FFFFFF")])
                    facts = record["protocolFacts"]
                    self.assertEqual(facts["sectorBytes"], 32768 if base == "LE25FU106B" else 65536)
                    self.assertEqual(facts["smallSectorErase"], ["D7"])
                    self.assertEqual(facts["maxTimeMs"]["pageProgram"], 2.5)
                    self.assertEqual(facts["read03Hz"], 30000000)

    def test_sanyo_fw_early_ab_only_devices_and_revision_changes(self):
        for model, code, flag in (("LE25FW106", "15", "ERSER"), ("LE25FW206M", "42", "ERSER"),
                                  ("LE25FW406M", "07", ""), ("LE25FW806M", "26", "ERROR")):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["idMatch"], [])
                self.assertEqual(record["verifiedValues"]["readId.byCommand"], {
                    "AB": dict(dummyBytes=2, addressBytes=1, firstAtA0Zero="62" + code,
                               firstAtA0One=code + "62", repeats=True)})
                status = chip["statusRegisters"]
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual(status["registers"][0]["editableMask"], "00")
                self.assertEqual(status["registers"][0]["bits"][5], flag)
                self.assertEqual(record["protocolFacts"]["reset"], "FF")
        fw206 = self.reviews["LE25FW206M"]
        self.assertEqual(fw206["identificationChange"]["previousCatalogValue"], "6226")
        self.assertNotIn("geometry.capacityBytes", fw206["reviewedFields"])
        self.assertEqual(fw206["geometryConflict"], dict(titleBytes=262144, readWrapBytes=524288))
        self.assertEqual(fw206["status"], "fields-reviewed")
        fw406 = self.reviews["LE25FW406M"]
        self.assertEqual(fw406["status"], "fields-reviewed")
        variants = fw406["modelVariantFacts"]
        self.assertEqual(variants["1.1"]["facts"]["smallSectorBytes"], 2048)
        self.assertEqual(variants["1.1"]["facts"]["sectorBytes"], 32768)
        for rev, flag in (("1.9.2", "ERSER"), ("2.2", "ERROR")):
            facts = variants[rev]["facts"]
            self.assertEqual(facts["sectorBytes"], 65536)
            self.assertNotIn("smallSectorErase", facts)
            self.assertEqual(facts["statusBit5"], flag)
        fw806 = self.reviews["LE25FW806M"]["modelVariantFacts"]["1.0"]["facts"]
        self.assertEqual(fw806["maxChipEraseMs"], 10000)
        self.assertEqual(fw806["typicalErrorThresholdMs"]["chipErase"], 20000)

    def test_sanyo_w81_qe_conflicting_id_is_not_a_catalog_match(self):
        record = self.reviews["LE25W81"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(self.chips["LE25W81"]["idMatch"], [])
        status = self.chips["LE25W81"]["statusRegisters"]
        self.assertEqual((status["source"], status["protocol"]), ("Datasheet", "datasheet-only"))
        self.assertEqual(status["writeCommands"], [])
        register, = status["registers"]
        self.assertEqual((register["readCommand"], register["bits"]), ("05", [""] * 8))
        self.assertEqual((register["readOnlyMask"], register["editableMask"]), ("FF", "00"))
        for field in ("geometry.capacityBytes", "geometry.pageBytes", "voltageMv.operatingRange", "readId.command"):
            self.assertNotIn(field, record["verifiedValues"])
        facts = record["modelVariantFacts"]["LE25W81QE"]["facts"]
        self.assertEqual((facts["capacityBytes"], facts["pageBytes"], facts["readStatus"]), (1048576, 256, "05"))
        self.assertEqual((facts["identificationText9F"], facts["table6Device"]), ("6226", "27"))
        self.assertEqual((facts["addressOneNoteAB"], facts["addressOneTextAB"]), ("27", "26"))
        self.assertEqual([doc["pages"]["identification"] for doc in record["documents"]], [[4, 13], [5, 14]])

    def test_sanyo_fw_page_rewrite_and_small_sector_limits(self):
        for model, response, chip_ms in (("LE25FW203A", "621600", 3000), ("LE25FW403A", "621100", 5000)):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["idMatch"], [dict(value=response, mask="FFFFFF")])
                facts = self.reviews[model]["protocolFacts"]
                self.assertEqual((facts["pageErase"], facts["pageProgram"], facts["pageWrite"]), ("DB", "02", "0A"))
                self.assertTrue(facts["pageWritePreservesUnloadedBytes"])
                self.assertEqual(facts["wpLowProtectedBottomBytes"], 65536)
                self.assertEqual(facts["maxTimeMs"]["chipErase"], chip_ms)
                self.assertEqual(facts["rewriteTiming"], [
                    dict(upToCycles=10000, maxPageEraseMs=20, maxPageWriteMs=22.5),
                    dict(upToCycles=100000, maxPageEraseMs=300, maxPageWriteMs=300)])
        for model, response, size, codes in (("LE25FW418A", "621062", 4096, ["D7"]),
                                              ("LE25FW806", "622662", 4096, ["D7", "20"]),
                                              ("LE25FW808", "622062", 8192, ["D7"])):
            with self.subTest(model=model):
                facts = self.reviews[model]["protocolFacts"]
                self.assertEqual(self.chips[model]["idMatch"], [dict(value=response, mask="FFFFFF")])
                self.assertEqual((facts["smallSectorBytes"], facts["smallSectorErase"]), (size, codes))
        self.assertEqual(self.reviews["LE25FW806"]["protocolFacts"]["read03Hz"], 30000000)
        fw808 = self.reviews["LE25FW808"]
        self.assertEqual(fw808["status"], "fields-reviewed")
        times = fw808["protocolFacts"]["pageProgramTimeMsByTable"]
        self.assertEqual((times["summary"]["max"], times["ac"]["max"]), (0.5, 0.8))

    def test_sanyo_s161_four_byte_cycle_and_low_power_program(self):
        record = self.reviews["LE25S161"]
        self.assertEqual(record["status"], "reviewed")
        self.assertEqual({doc["version"][-1] for doc in record["documents"]}, {"2", "3"})
        self.assertEqual(record["verifiedValues"]["readId.byCommand"]["9F"]["response"], "62161500")
        self.assertEqual(self.chips["LE25S161"]["idMatch"], [dict(value="621615", mask="FFFFFF")])
        self.assertEqual(self.chips["LE25S161"]["statusRegisters"]["registers"][0]["bits"][6], "SUS")
        facts = record["protocolFacts"]
        self.assertEqual((facts["read03Hz"], facts["dualReadHz"], facts["read0BHz"]), (33330000, 50000000, 70000000))
        self.assertEqual(facts["maxTimeMs"], dict(pageProgram=0.7, lowPowerPageProgram=1.2, writeStatus=8,
                                                   smallSectorErase=120, sectorErase=150, chipErase=2400))
        self.assertEqual(facts["protectionEdgeByTb"], ["top", "bottom"])

    def test_st93c46_st93c56_and_st93c66_organization_specific_write_units(self):
        for family, capacity, organizations in (
            ("ST93C46", 128, ((8, 128, 7, 1), (16, 64, 6, 2))),
            ("ST93C56", 256, ((8, 256, 9, 1), (16, 128, 8, 2))),
            ("ST93C66", 512, ((8, 512, 9, 1), (16, 256, 8, 2))),
        ):
            for bits, words, address_bits, write_bytes in organizations:
                model = f"{family}@{bits}"
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=write_bytes))
                    self.assertEqual(chip["voltageMv"]["selected"], 5000)
                    self.assertEqual(record["status"], "reviewed")
                    self.assertEqual(record["verifiedValues"]["memoryOrganization"],
                                     dict(wordBits=bits, wordCount=words, addressBits=address_bits, orgPin=True))
                    self.assertEqual(record["verifiedValues"]["writeUnitBytes"], write_bytes)
                    self.assertEqual(record["verifiedValues"]["clockHz.maximum"], 1000000)

    def test_st_m95m01_voltage_variant_datasheet_values(self):
        for model, voltage_min, maximum_clock in (
            ("M95M01R", 1800, 16000000),
            ("M95M01W", 2500, 5000000),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=131072, pageBytes=256))
                self.assertEqual(chip["voltageMv"]["selected"], 5000)
                self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"],
                                 ["BUSY", "WEL", "BP0", "BP1", "", "", "", "SRWD"])
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(chip["statusRegisters"]["source"], "Datasheet")
                self.assertEqual(record["protocolFacts"]["addressBytes"], 3)
                self.assertEqual(record["protocolFacts"]["maxClockHz"], maximum_clock)
                self.assertEqual(record["verifiedValues"]["voltageMv.operatingRange"],
                                 dict(min=voltage_min, max=5500))
                self.assertEqual(record["verifiedValues"]["clockHz.maximum"], maximum_clock)
                self.assertEqual(record["verifiedValues"]["writeCycleMaximumMs"], 5)
                self.assertEqual(record["documents"][0]["pageCount"], 46 if model == "M95M01R" else 37)

    def test_st_eeprom_address_and_write_constraints(self):
        for name, address_bytes, opcode_bits in (("M95020", 1, 0), ("M95040", 1, 1),
                                                 ("M95080", 2, 0), ("ST95P08", 1, 2)):
            facts = self.reviews[name]["protocolFacts"]
            self.assertEqual((facts["addressBytes"], facts["addressBitsInOpcode"]), (address_bytes, opcode_bits))
        for suffix, hz in (("3", 2100000), ("6", 5000000), ("3-6", 2100000)):
            facts = self.reviews["M35080-" + suffix]["protocolFacts"]
            self.assertEqual(facts["maxClockHz"], hz)
            self.assertEqual(facts["ordinaryWriteStart"], 32)
            self.assertEqual(facts["incrementOnly"]["command"], "07")
            self.assertEqual(facts["incrementOnly"]["clocks"], 40)

    def test_legacy_serial_write_units_and_interfaces(self):
        for model, page in (("NMC9306_16bits", 2), ("HT24LC64", 32),
                            ("HT93LC46@8", 1), ("HT93LC46@16", 2),
                            ("HT93LC56@8", 1), ("HT93LC56@16", 2),
                            ("HT93LC86@8", 1), ("HT93LC86@16", 2)):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], page)
                self.assertNotIn("profile", self.chips[model])
        for model, identifier in (("NX25P80", "EF2014"), ("NX25P16", "EF2015"),
                                  ("NX25P32", "EF2016"), ("Pm25LQ040B", "7F9D7E")):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["idMatch"], [dict(value=identifier, mask="FFFFFF")])
        chip = self.chips["KB9012 (EDI)"]
        self.assertEqual(chip["bus"], "SPI_EC")
        self.assertNotIn("statusRegisters", chip)
        self.assertEqual(chip["clockHz"], 0)
        self.assertEqual(self.reviews["KB9012 (EDI)"]["verifiedValues"]["interface.readCommand"], "30")
        chip = self.chips["F35SQA001G-WWT"]
        self.assertEqual(chip["idMatch"], [dict(value="CD71", mask="FFFF")])
        self.assertEqual(chip["statusRegisters"]["regtype"], 10)
        self.assertEqual([w["command"] for w in chip["statusRegisters"]["writeCommands"]], ["1FA0", "1FB0"])
        for model, page in (("HT93LC66@8", 1), ("HT93LC66@16", 2)):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], page)
        self.assertEqual(self.chips["PCF8582C"]["geometry"]["pageBytes"], 2)
        self.assertEqual(self.reviews["PCF8582C"]["verifiedValues"]["maximumWriteTransferBytes"]["value"], 2)
        rf = self.reviews["AT24RF08C"]["protocolFacts"]
        self.assertEqual((rf["baseAddress7Bit"], rf["sequentialReadBoundaryBytes"], rf["maxClockHz"]), (0x54, 128, 100000))
        self.assertNotIn("i2cRead", self.chips["AT24RF08C"])
        self.assertNotIn("i2cRead", self.chips["PCA9500"])
        self.assertEqual(self.reviews["PCA9500"]["verifiedValues"]["voltageWriteOperatingRangeMv"]["value"], dict(min=2500, max=3600))

    def test_dataflash_id_length_is_independent_of_page_mode(self):
        for model, prefix, pages, native in (("AT45DB641E", "1F280001", 32768, 264),
                                             ("AT45DB642D", "1F280000", 8192, 1056)):
            for name in (model, f"{model}_page{native}"):
                with self.subTest(model=name):
                    chip, record = self.chips[name], self.reviews[name]
                    self.assertEqual(chip["idMatch"], [dict(value=prefix, mask="FFFFFFFF")])
                    self.assertTrue(record["verifiedValues"]["readId.fullSequence"].startswith(prefix))
                    self.assertEqual(record["protocolFacts"]["pageSizeBitRequired"], int(name == model))
                    self.assertEqual(record["protocolFacts"]["addressing"]["pageCount"], pages)

    def test_dataflash_page_modes_and_status_polarity(self):
        chip = self.chips["AT45DB321C"]
        self.assertEqual(chip["bus"], "SPI_DATAFLASH")
        self.assertNotIn("statusRegisters", chip)
        self.assertEqual(chip["geometry"], dict(capacityBytes=8192 * 528, pageBytes=528))
        status = self.reviews["AT45DB321C"]["verifiedValues"]["statusRegisters.layout"]["value"]
        self.assertEqual((status["readCommand"], status["readyValue"], status["dummyByteRequiredAboveHz"]),
                         ("D7", "80", 25000000))
        self.assertEqual(status["bitsLowFirst"][6], "COMP")
        for model, size, count, density in (("AT45DB021E", 264, 1024, "0101"), ("AT45DB161E", 528, 4096, "1011")):
            record = self.reviews[model]
            facts = record["protocolFacts"]
            self.assertEqual((facts["pageModes"]["native"], facts["pageModes"]["pageCount"]), (size, count))
            self.assertTrue(facts["pageModes"]["reversible"])
            self.assertEqual(facts["statusPageSizeBit"]["binary"], 1)
            self.assertEqual(record["verifiedValues"]["dataflashStatusDensityBits5to2"]["value"], density)
        self.assertEqual(self.reviews["AT45DB021E"]["verifiedValues"]["statusBitsLowFirst"]["value"][1][:3], ["", "", ""])
        self.assertIn("8782L", self.reviews["AT45DB161E"]["documents"][0]["version"])
        self.assertFalse(self.reviews["AT45DB161E"]["revisionDiscrepancy"]["appliedToCatalog"])
        for model in ("AT45DB011D", "AT45DB041D", "AT45DB081D", "AT45DB321D"):
            modes = self.reviews[model]["protocolFacts"]["pageModes"]
            self.assertTrue(modes["oneTime"] and modes["powerCycleRequired"])
            self.assertFalse(modes["reversible"])
        for model, count, page in (("AT45DB021D_page256", 1024, 256), ("AT45DB021D_page264", 1024, 264),
                                   ("AT45DB161D_page512", 4096, 512), ("AT45DB161D_page528", 4096, 528),
                                   ("AT45DB642D", 8192, 1024), ("AT45DB642D_page1056", 8192, 1056)):
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["bus"], "SPI_DATAFLASH")
                self.assertEqual(chip["geometry"], dict(capacityBytes=count * page, pageBytes=page))
                self.assertNotIn("statusRegisters", chip)
                values = self.reviews[model]["verifiedValues"]
                self.assertEqual(values["statusRegisters.layout"]["readCommand"], "D7")
                self.assertEqual(values["statusRegisters.layout"]["readyValue"], "80")
                self.assertTrue(values["pageModeConfiguration"]["oneTime"])

    def test_atmel_model_specific_identification_and_status(self):
        for model, identifier in (("AT25DF161", "1F4602"), ("AT25SF041", "1F8401"),
                                   ("AT45DB321E", "1F2701"), ("AT45DB321E_page512", "1F2701")):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["idMatch"], [dict(value=identifier, mask="FFFFFF")])
        for model in ("AT45DB321E", "AT45DB321E_page512", "AT45DB641E", "AT45DB641E_page264"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["bus"], "SPI_DATAFLASH")
                self.assertNotIn("statusRegisters", self.chips[model])
                self.assertTrue(self.reviews[model]["protocolFacts"]["pageModes"]["reversible"])
                self.assertEqual(self.reviews[model]["protocolFacts"]["blockEraseOpcode"], "50")
        self.assertEqual(self.chips["AT26F004"]["geometry"]["pageBytes"], 1)
        status = self.chips["AT26DF041"]["statusRegisters"]
        self.assertEqual(status["registers"][0]["bits"], ["RDY/BUSY", "", "DENSITY0", "DENSITY1", "DENSITY2", "DENSITY3", "", ""])
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(self.chips["AT26DF041"]["manufacturer"], "ATMEL")
        facts = self.reviews["AT26DF041"]["protocolFacts"]
        self.assertEqual([(p["opcode"], p["dataBytes"]) for p in facts["programCommands"]],
                         [("02", 1), ("11", 256), ("82", 256)])
        self.assertEqual(facts["operationMaxUsByCommand"],
                         {"02": 30, "11": 5000, "82": 12000, "81": 8000, "50": 10000, "20": 12000})
        self.assertEqual(self.reviews["AT25DF512"]["status"], "fields-reviewed")
        status = self.chips["AT25DF161"]["statusRegisters"]
        self.assertEqual([(r["readCommand"], r["readLength"], r["readByteIndex"]) for r in status["registers"]],
                         [("05", 2, 0), ("05", 2, 1)])
        self.assertTrue(all(r["editableMask"] == "00" for r in status["registers"]))

    def test_atmel_df_identification_and_erase_limits(self):
        match = self.chips["AT25DF081"]["idMatch"]
        self.assertEqual(match, [{"value": "1F4502", "mask": "FFFFFF"}])
        self.assertEqual(match, self.chips["AT25DL081"]["idMatch"])
        self.assertNotEqual(match, self.chips["AT26DF081"]["idMatch"])
        for model, response in (("AT25DF081", "1F450200"), ("AT25DL081", "1F45020100")):
            transaction = self.reviews[model]["verifiedValues"]["readId.transaction"]["value"]
            self.assertEqual(transaction["responseHex"], response)
            self.assertEqual(transaction["responseLength"], 4 + transaction["ediLength"])
        for model in ("AT26DF161", "AT26DF321"):
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(facts["chipEraseRestriction"]["avoidOpcodes"], ["60", "C7"])
            self.assertEqual(set(self.reviews[model]["verifiedValues"]["eraseBytesByCommand"]),
                             {"20", "52", "D8"})
        self.assertEqual(self.reviews["AT25F512B"]["verifiedValues"]["eraseBytesByCommand"]["D8"], 32768)
        self.assertEqual(self.reviews["AT25DF641"]["protocolFacts"]["maxRead03Hz"], 45000000)
        self.assertEqual(self.reviews["AT26F004"]["protocolFacts"]["operationMaxMs"]["erase4KiB"], 350)

    def test_atmel_similar_names_do_not_establish_identity(self):
        for model, candidate in (("AT25DF041", "AT25DF041A"), ("AT26DF081", "AT26DF081A"),
                                 ("AT26DF321A", "AT26DF321"), ("AT25SF321A", "AT25SF321"),
                                 ("AT25F2048A", "AT25F2048"), ("AT25F4096A", "AT25F4096"),
                                 ("AT25F004", "AT26F004"), ("AT26DL81", "AT25DL081"),
                                 ("AT25XFF81A", "AT25FF081A")):
            with self.subTest(model=model):
                review = self.reviews[model]
                self.assertEqual(review["status"], "pending")
                self.assertEqual(review["reviewedFields"], [])
                self.assertIn(candidate, review["candidateModelFacts"])
                for name, evidence in review["candidateModelFacts"].items():
                    self.assertFalse(evidence["appliedToCatalog"])
                    self.assertEqual(evidence["facts"]["readId"]["responseBytes"],
                                     self.chips[name]["idMatch"][0]["value"])
        for model in ("AT26DL81", "AT25XFF81A"):
            self.assertEqual(self.chips[model]["geometry"]["capacityBytes"], 0)

    def test_atmel_legacy_addressing_protection_and_erase(self):
        legacy = self.reviews["AT25F512"]["protocolFacts"]
        self.assertEqual(legacy["addressBitsMustBeZero"], [16])
        self.assertFalse(legacy["sequentialReadWrap"])
        for model, identifier, page in (("AT25F512", "1F60", 256), ("AT25F512A", "1F65", 128)):
            chip = self.chips[model]
            self.assertEqual(chip["geometry"]["pageBytes"], page)
            self.assertEqual(chip["idMatch"], [{"value": identifier, "mask": "FFFF"}])
            read = self.reviews[model]["verifiedValues"]["readId.transaction"]["value"]
            self.assertEqual((read["opcode"], read["responseHex"]), ("15", identifier))
        self.assertEqual(self.chips["AT25F512"]["idMatch"], self.chips["AT25F1024"]["idMatch"])
        self.assertNotEqual(self.chips["AT25F512"]["geometry"]["capacityBytes"],
                            self.chips["AT25F1024"]["geometry"]["capacityBytes"])
        self.assertEqual(self.reviews["AT25F1024x"]["verifiedValues"]["readIdOpcodeByModel"],
                         {"AT25F1024": "15", "AT25F1024A": "15"})
        self.assertEqual(self.chips["AT25F1024x"]["statusRegisters"]["registers"],
                         self.chips["AT25F1024A"]["statusRegisters"]["registers"])
        register = self.chips["AT25F4096"]["statusRegisters"]["registers"][0]
        self.assertEqual((register["bits"][4], register["editableMask"], register["readOnlyMask"]),
                         ("BP2", "1C", "E3"))
        for model, block in (("AT25FS010", 32768), ("AT25FS040", 65536)):
            values = self.reviews[model]["verifiedValues"]
            self.assertEqual(values["readId.transaction"]["value"]["opcode"], "9F")
            erase = values["eraseBytesByCommand"]
            self.assertEqual([erase[op] for op in ("20", "D7", "52", "D8")], [4096, 4096, block, block])

    def test_adesto_status_sequences_and_revision_specific_limits(self):
        for model in ("AT25DN256", "AT25DF256", "AT25DN512C", "AT25DF512C", "AT25DN011", "AT25DF011",
                      "AT25XE011", "AT25XV021A", "AT25DF041B", "AT25XE041B"):
            with self.subTest(model=model):
                regs = self.chips[model]["statusRegisters"]["registers"]
                self.assertEqual([(x["readCommand"], x["readLength"], x["readByteIndex"]) for x in regs],
                                 [("05", 2, 0), ("05", 2, 1)])
                self.assertEqual(regs[1]["bits"], ["RDY/BSY", "", "", "", "RSTE", "", "", ""])
        for model in ("AT25DF256", "AT25DF512C", "AT25DF011", "AT25XE011"):
            limits = self.reviews[model]["verifiedValues"]["voltageByTemperature"]["value"]
            self.assertEqual([(x["minC"], x["minMv"]) for x in limits], [(-40, 1700), (-10, 1650)])
        for model in ("AT25SF041", "AT25SF081", "AT25SF161", "AT25SF321"):
            status = self.chips[model]["statusRegisters"]
            self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
            self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
            self.assertEqual(status["registers"][0]["bits"][5:7], ["TB", "SEC"])
        for model in ("AT25SF041B", "AT25SF081B"):
            status = self.chips[model]["statusRegisters"]
            self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0]), dict(command="31", registers=[1])])
            self.assertEqual(status["registers"][0]["bits"][5:7], ["BP3", "BP4"])
            self.assertEqual(status["registers"][1]["bits"][2::5], ["P_SUS", "E_SUS"])
            self.assertEqual(self.reviews[model]["protocolFacts"]["minSupplyMvByVoltageCode"], {"B": 2700, "D": 2500})
        self.assertEqual(self.chips["AT25SF041x"]["statusRegisters"]["writeCommands"], [])
        self.assertEqual(self.chips["AT25SF321"]["idMatch"], self.chips["AT25SF321B"]["idMatch"])
        self.assertEqual(self.reviews["AT25SF321"]["protocolFacts"]["operationMaxMs"]["pageProgram"], 5)
        dq = self.reviews["AT25DQ161"]["protocolFacts"]
        self.assertEqual(dq["maxRead03Hz"], 40000000)
        self.assertEqual(dq["configurationRegister"]["qeBit"], 7)
        for model in ("AT25SF161B", "AT25SF321B", "AT25SF641B", "AT25QF641B"):
            status = self.chips[model]["statusRegisters"]
            self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "15"])
            self.assertEqual([w["command"] for w in status["writeCommands"]], ["01", "31", "11"])
        self.assertEqual(self.chips["AT26DF321"]["idMatch"][0]["value"], "1F4700")
        self.assertEqual(self.chips["AT26DF321"]["statusRegisters"]["registers"][0]["editableMask"], "00")

    def test_sst25_byte_program_and_status_enable_sequences(self):
        for suffix in ("LF020A", "LF040A", "LF080A", "VF010", "VF010A", "VF020", "VF040", "VF080",
                       "VF512", "VF512A", "VF010(A)", "VF512(A)"):
            model = "SST25" + suffix
            chip = self.chips[model]
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(chip["geometry"]["pageBytes"], 1)
            self.assertEqual((facts["aaiCommand"], facts["aaiUnitBytes"]), ("AF", 1))
            self.assertEqual(facts["statusWriteEnableCommand"], "50")
            self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
            self.assertEqual(chip["statusRegisters"]["registers"][0]["readOnlyMask"], "FF")
        for suffix in ("VF016B", "VF020B", "VF032B", "VF040B", "VF040B.REMS", "VF080B",
                       "WF512", "WF010", "WF020", "WF040", "WF080"):
            model = "SST25" + suffix
            chip = self.chips[model]
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(chip["geometry"]["pageBytes"], 1)
            self.assertEqual((facts["aaiCommand"], facts["aaiUnitBytes"]), ("AD", 2))
            self.assertEqual(facts["statusWriteEnableCommand"], "06")
            mask = {"VF020B": "0C", "WF512": "0C", "WF010": "0C", "WF020": "0C",
                    "VF040B.REMS": "00"}.get(suffix, "1C")
            self.assertEqual(chip["statusRegisters"]["registers"][0]["editableMask"], mask)
        for model, size in (("SST25VF010A", 32768), ("SST25VF512A", 32768), ("SST25VF040B", 65536)):
            self.assertEqual(self.reviews[model]["verifiedValues"]["eraseBytesByCommand"]["D8"], size)
        for model in ("SST25PF040C", "SST25WF020A", "SST25WF040B", "SST25WF080B"):
            record = self.reviews[model]
            self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 256)
            self.assertEqual(record["verifiedValues"]["eraseBytesByCommand"]["D7"], 4096)
            self.assertEqual(record["protocolFacts"]["readIdResponseHex"], self.chips[model]["idMatch"][0]["value"] + "00")

    def test_sst26_status_layout_and_separate_block_protection(self):
        for model, mask in (("SST26VF020A", "0C"), ("SST26VF040A", "1C"), ("SST26VF080A", "1C")):
            status = self.chips[model]["statusRegisters"]
            sr, config = status["registers"]
            self.assertEqual(sr["editableMask"], mask)
            self.assertEqual(sr["bits"][6:], ["", "BPL"])
            self.assertEqual(config["readCommand"], "35")
            self.assertEqual(config["bits"], ["", "IOC", "VLP", "SEC", "WSE", "WSP", "RSTHLD", "WPEN"])
            self.assertEqual(config["readOnlyMask"], "FF")
            self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])
        for suffix, bits in (("VF016B", 48), ("VF032B", 80), ("VF064B", 144), ("WF040B", 24),
                             ("WF080B", 32), ("WF016B", 48), ("WF064C", 144)):
            model = "SST26" + suffix
            sr, config = self.chips[model]["statusRegisters"]["registers"]
            self.assertEqual(sr["bits"], ["BUSY", "WEL", "WSE", "WSP", "WPLD", "SEC", "", "BUSY"])
            self.assertEqual(config["bits"][6], "RSTHLD" if suffix == "WF064C" else "")
            self.assertEqual((sr["readOnlyMask"], config["readOnlyMask"]), ("FF", "FF"))
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(facts["blockProtection"]["registerBits"], bits)
            counts = facts["blockEraseD8"]["blockCountByBytes"]
            self.assertEqual(sum(int(size) * count for size, count in counts.items()),
                             self.chips[model]["geometry"]["capacityBytes"])
        for model in ("SST26VF016B", "SST26VF032B", "SST26VF064B"):
            facts = self.reviews[model + "(A)"]["protocolFacts"]
            self.assertEqual(facts["powerUpIOCByModel"], {model: 0, model + "A": 1})

    def test_adesto_high_density_protection_and_write_lengths(self):
        for model in ("AT25SF128A", "AT25QF128A", "AT25xF128A"):
            status = self.chips[model]["statusRegisters"]
            sr1, sr2, sr3 = status["registers"]
            self.assertEqual(sr1["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", "SRP0"])
            self.assertEqual((sr1["editableMask"], sr2["editableMask"], sr3["editableMask"]), ("1C", "40", "00"))
            self.assertEqual(sr2["oneTimeMask"], "38")
            self.assertEqual(status["writeCommands"], [dict(command=op, registers=[i])
                                                       for i, op in enumerate(("01", "31", "11"))])
        for model in ("AT25SF641", "AT25QF641", "AT25xF641", "AT25SL641", "AT25QL641",
                      "AT25SL128A", "AT25QL128A", "AT25xL128A", "AT25SL321", "AT25QL321"):
            status = self.chips[model]["statusRegisters"]
            self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(facts["statusWriteByteCounts"], {"01": [1, 2], "31": [1]})
            if model.endswith("321"):
                for register in status["registers"]:
                    self.assertEqual(register["bits"][2:7], [""] * 5)
                    self.assertEqual(register["readOnlyMask"], "FF")
        record = self.reviews["AT25QL641"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(record["verifiedValues"]["eraseBytesByCommand"],
                         {"20": 4096, "52": 32768, "D8": 65536, "60": 8388608})

    def test_adesto_erase_scope_and_protection_modes(self):
        for model in ("AT25DN256", "AT25DF256", "AT25DN512C", "AT25DF512C", "AT25XE512C",
                      "AT25DN011", "AT25DF011", "AT25XE011"):
            with self.subTest(model=model):
                erase = self.reviews[model]["verifiedValues"]["eraseBytesByCommand"]
                self.assertEqual((erase["81"], erase["52"], erase["D8"]), (256, 32768, 32768))
                self.assertEqual(erase["62"], self.chips[model]["geometry"]["capacityBytes"])
        for model in ("AT25DF021A", "AT25XE021A", "AT25XV021A", "AT25DF041B", "AT25XE041B", "AT25XV041B"):
            with self.subTest(model=model):
                self.assertEqual(self.reviews[model]["verifiedValues"]["eraseBytesByCommand"]["D8"], 65536)
                sr1 = self.chips[model]["statusRegisters"]["registers"][0]
                self.assertEqual(sr1["bits"][6], "SPM")
                self.assertEqual(sr1["editableMask"], "00")
        self.assertEqual(self.reviews["AT25DL081"]["protocolFacts"]["maxRead03Hz"], 40000000)
        self.assertEqual(self.chips["AT25DF81A"]["statusRegisters"]["registers"],
                         self.chips["AT25DF081A"]["statusRegisters"]["registers"])

    def test_macronix_status_write_constraints_and_parallel_units(self):
        for model, bit6 in (("MX25L1605", "Program/erase error"), ("MX25L3205", "Program/erase error"),
                            ("MX25L1605D", "CP"), ("MX25L1608D", "CP")):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["source"], "Datasheet")
                self.assertEqual(status["registers"][0]["bits"][6], bit6)
                self.assertEqual(int(status["registers"][0]["editableMask"], 16) & 0x40, 0)
        register = self.chips["MX25L2026C"]["statusRegisters"]["registers"][0]
        self.assertEqual(register["bits"][6], "BP4")
        self.assertEqual(int(register["editableMask"], 16) & 0x40, 0)
        for model in ("MX25L3273E", "MX25L6439E", "MX25L3255E", "MX25L6475E"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                configured = model != "MX25L3255E"
                self.assertEqual(status["protocol"], "catalog-status-v1" if configured else "datasheet-only")
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])] if configured else [])
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "15", "2B"])
                self.assertEqual(status["registers"][1]["bits"], ["", "", "", "TB", "", "", "", "DC"])
                self.assertEqual(status["registers"][1]["oneTimeMask"], "00")
                framing = self.reviews[model]["verifiedValues"]["statusRegisters.configuration.writeFraming"]["value"]
                self.assertEqual(framing["byteOrder"], ["SR1", "CR"])
        status = self.chips["MX25L25735E"]["statusRegisters"]
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "2B"])
        self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])
        self.assertEqual(status["registers"][1]["editableMask"], "00")
        lock = self.reviews["MX25L25735E"]["verifiedValues"]["statusRegisters.security.lockCommand"]["value"]
        self.assertEqual((lock["command"], lock["dataByteCount"]), ("2F", 0))
        for model, page in (("MX29F001B", 1), ("MX29F002(N)T", 1), ("MX29GL320EH/L", 32),
                            ("MSM16811_8bits", 1), ("MSM16811_16bits", 2),
                            ("MSM16912_8bits", 1), ("MSM16912_16bits", 2)):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], page)
        self.assertEqual(self.chips["MX29GL320EH/L"]["idMatch"], [dict(value="C27E1000", mask="FFFFFFFF")])
        for model in ("MSM16912_8bits", "MSM16912_16bits"):
            self.assertEqual(self.chips[model]["geometry"]["capacityBytes"], 256)
            self.assertNotIn("profile", self.chips[model])

    def test_winbond_exact_variants_and_nand_status(self):
        status = self.chips["W25X05CL"]["statusRegisters"]
        self.assertEqual(len(status["registers"]), 1)
        self.assertEqual(status["registers"][0]["bits"], ["BUSY", "WEL", "BP0", "BP1", "", "TB", "", "SRP"])
        self.assertEqual(status["registers"][0]["editableMask"], "0C")
        status = self.chips["W25Q40BV"]["statusRegisters"]
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
        self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
        chip = self.chips["W25Q128.JW.DTR"]
        self.assertEqual(chip["idMatch"], [dict(value="EF8018", mask="FFFFFF")])
        self.assertEqual(chip["voltageMv"]["selected"], 1800)
        self.assertEqual(chip["statusRegisters"]["registers"][2]["bits"][7], "HOLD/RST")
        self.assertEqual(self.chips["W25Q32JW...Q"]["statusRegisters"]["registers"][1]["bits"][1], "QE (fixed 1)")
        self.assertEqual(self.chips["W25Q256JW_1.8V"]["geometry"], dict(capacityBytes=33554432, pageBytes=256))
        self.assertEqual(self.chips["W25Q256JW_1.8V"]["voltageMv"]["selected"], 0)
        status = self.chips["W25N02JW"]["statusRegisters"]
        self.assertEqual(status["registers"][0]["bits"][2:7], ["TB", "BP0", "BP1", "BP2", "BP3"])
        self.assertEqual([w["command"] for w in status["writeCommands"]], ["1FA0", "1FB0"])
        self.assertEqual(self.reviews["W25N02JW"]["protocolFacts"]["readId"]["dummyClocks"], 8)
        for model in ("W25X10BL", "W25X20BL", "W25X40BL", "W25X16BV", "W25X32BV", "W25X64BV",
                      "W25X10L", "W25X20L", "W25X40L", "W25X80L"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(len(status["registers"]), 1)
                self.assertEqual(status["registers"][0]["bits"][6], "")
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])

    def test_st_serial_write_units_and_supply_options(self):
        for density in ("46", "56", "66", "76", "86"):
            for bits, size in ((8, 1), (16, 2)):
                with self.subTest(density=density, bits=bits):
                    self.assertEqual(self.chips[f"M93C{density}@{bits}"]["geometry"]["pageBytes"], size)
                    record = self.reviews[f"M93C{density}@{bits}"]
                    self.assertEqual(record["status"], "reviewed")
                    self.assertEqual(record["protocolFacts"]["organizationBits"], bits)
                    self.assertEqual(record["protocolFacts"]["addressBits"],
                                     self.reviews[f"M93C{density}"]["protocolFacts"]["writeAddressBitsByOrganization"][str(bits)])
        for model in ("M93S46", "M93S46R", "M93S66R", "M93S56_16bits"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 8)
                self.assertNotIn("profile", self.chips[model])
                command = self.reviews[model]["verifiedValues"]["serialCommandFormat"]["value"]["commands"]["PAWRITE"]
                self.assertEqual(command["opcode"], "11")
                record = self.reviews[model]
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["protocolFacts"]["pageWriteWords"], command["dataWordsMax"])
                self.assertEqual(record["protocolFacts"]["maxClockHz"], 500000 if model.endswith("R") else 1000000)
                self.assertIsNone(record["protocolFacts"]["eraseOpcodeBits"])
        for model in ("M93S46R", "M93S66R"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["voltageMv"]["selected"], 3300)
                self.assertEqual(self.reviews[model]["verifiedValues"]["voltageWriteOperatingRangeMv"]["value"], dict(min=1800, max=3600))
        self.assertEqual(self.chips["ST24C04"]["geometry"]["pageBytes"], 8)
        self.assertNotIn("i2cRead", self.chips["ST24C04"])

    def test_microchip_and_eon_exact_catalog_facts(self):
        for model, capacity, page in (
            ("24FC01", 128, 8), ("24FC02", 256, 8), ("24FC04", 512, 16),
            ("24FC08", 1024, 16), ("24FC16", 2048, 16), ("24AA32", 4096, 8),
            ("24FC32", 4096, 8),
        ):
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=page))
                self.assertEqual(chip["idMatch"], [])
                self.assertNotIn("i2cRead", chip)
                self.assertNotIn("profile", chip)
                self.assertEqual(self.reviews[model]["status"], "fields-reviewed" if model == "24AA32" else "reviewed")
                self.assertEqual(chip["voltageMv"]["selected"], 5000)
        self.assertEqual(self.reviews["24AA32"]["verifiedValues"]["writeCacheBytes"]["value"], 64)
        self.assertEqual(self.reviews["24FC32"]["protocolFacts"]["protocol"], "SE2.bus, stated functionally equivalent to standard I2C")
        for model, identifier, capacity in (
            ("EN25QH32B", "1C7016", 4194304), ("EN25QX128A", "1C7118", 16777216),
        ):
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(chip["geometry"]["capacityBytes"], capacity)
                self.assertEqual(chip["geometry"]["pageBytes"], 256)
                self.assertEqual(chip["voltageMv"]["selected"], 2700)
                self.assertEqual(self.reviews[model]["status"], "reviewed")
                self.assertEqual(chip["statusRegisters"]["source"], "Datasheet")
                self.assertNotIn("profile", chip)
        self.assertEqual(self.reviews["EN25QH32B"]["verifiedValues"]["statusRegisterEvidenceByRevision"][0]["documentModel"], "EN25QH32B (2B)")
        status = self.chips["EN25QX128A"]["statusRegisters"]
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "15"])
        self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])
        self.assertEqual(status["registers"][1]["oneTimeMask"], "38")
        sr3 = self.reviews["EN25QX128A"]["verifiedValues"]["statusRegisters"]["registers"][2]
        self.assertEqual(sr3["bitsLowFirst"][2:], status["registers"][2]["bits"][2:])
        self.assertEqual(sr3["bitsLowFirst"][7], "HRSW")

    def test_eon_parallel_byte_programming_and_mode_specific_ids(self):
        for model, identifier, supply, sectors, sector_ms, chip_ms in (
            ("EN29F010", "7F1C0020", 5000, [16384] * 8, 5000, 35000),
            ("EN29LV640B", "7F1C00CB", 3300, [8192] * 8 + [65536] * 127, 2000, 140000),
        ):
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts = review["protocolFacts"]
                self.assertEqual(chip["geometry"]["pageBytes"], 1)
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFFFF")])
                self.assertEqual(chip["voltageMv"]["selected"], supply)
                self.assertEqual(chip["clockHz"], 0)
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)
                self.assertEqual(review["status"], "reviewed")
                self.assertEqual(review["remainingFields"], [])
                self.assertEqual(review["verifiedValues"]["sectorBytesInAddressOrder"], sectors)
                self.assertEqual(sum(sectors), chip["geometry"]["capacityBytes"])
                self.assertEqual(facts["byteProgramBytes"], 1)
                self.assertFalse(facts["pageProgramSupported"])
                self.assertFalse(facts["multipleSectorEraseSupported"])
                self.assertEqual(facts["byteProgramMaxUs"], 200)
                self.assertEqual(facts["sectorEraseMaxMs"], sector_ms)
                self.assertEqual(facts["chipEraseMaxMs"], chip_ms)
                for voltage in review["verifiedValues"]["voltageBySpeedGradeMv"].values():
                    self.assertLessEqual(voltage["min"], supply)
                    self.assertLessEqual(supply, voltage["max"])
        f010 = self.reviews["EN29F010"]["protocolFacts"]
        self.assertEqual(f010["unlockAddresses"], ["555", "2AA"])
        self.assertEqual(f010["manufacturerAddresses"], ["000", "100"])
        self.assertEqual(f010["deviceAddress"], "001")
        lv640 = self.reviews["EN29LV640B"]["protocolFacts"]
        self.assertEqual(lv640["byteMode"]["unlockAddresses"], ["AAA", "555"])
        self.assertEqual(lv640["byteMode"]["manufacturerAddresses"], ["000", "200"])
        self.assertEqual(lv640["byteMode"]["deviceAddress"], "002")
        self.assertEqual(lv640["byteMode"]["deviceId"], "CB")
        self.assertEqual(lv640["wordMode"]["deviceId"], "22CB")
        self.assertEqual(lv640["wordMode"]["programUnitBytes"], 2)
        self.assertFalse(lv640["cfiQuery"]["multiByteWriteSupported"])
        self.assertFalse(lv640["cfiQuery"]["pageModeSupported"])
        self.assertEqual(lv640["cfiQuery"]["byteWordWriteMaximumUs"], 512)
        self.assertEqual(lv640["cfiQuery"]["sectorEraseMaximumMs"], 16384)

    def test_eon_gl064_uniform_variants_buffer_erratum_and_command_conflicts(self):
        chip, record = self.chips["EN29GL064H/L"], self.reviews["EN29GL064H/L"]
        facts = record["protocolFacts"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=8388608, pageBytes=0))
        self.assertEqual(chip["idMatch"], [dict(value="7F1C7E0C01", mask="FFFFFFFFFF")])
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(facts["geometry"]["sectorBytesAscending"], [65536] * 128)
        self.assertEqual(facts["geometry"]["pageReadBytes"], 16)
        self.assertEqual(facts["geometry"]["writeBufferFeatureBytes"], 32)
        self.assertEqual(facts["identification"]["manufacturerWordOffsetsHex"], ["000", "100"])
        self.assertEqual(facts["identification"]["manufacturerByteOffsetsHex"], ["000", "200"])
        self.assertEqual(facts["identification"]["deviceByteOffsetsHex"], ["X02", "X1C", "X1E"])
        self.assertTrue(facts["identification"]["catalogConcatenatesNoncontiguousReads"])
        self.assertFalse(facts["identification"]["highVoltageA9AutoselectSupported"])
        self.assertEqual(facts["commands"]["word"]["program"][:3],
                         [["555", "AA"], ["2AA", "55"], ["555", "A0"]])
        self.assertEqual(facts["commands"]["byte"]["program"][:3],
                         [["AAA", "AA"], ["555", "55"], ["AAA", "A0"]])
        self.assertEqual(facts["commands"]["byteBufferAbortResetAsPrinted"][-1], ["555", "F0"])
        self.assertEqual(facts["programPolicy"]["commandTableCountMaximumAsPrinted"], 31)
        self.assertEqual(facts["protection"]["byteLockRegisterEntryAsPrinted"][1], ["55", "55"])
        self.assertEqual(facts["protection"]["uniformPpbGroups"], 38)
        self.assertEqual(facts["protection"]["userWritableLockRegisterBits"], [0])
        self.assertFalse(facts["protection"]["passwordProtectionSupported"])
        self.assertFalse(facts["erasePolicy"]["multipleSectorSelectionCommandsSupported"])
        self.assertEqual(facts["erasePolicy"]["eraseSuspendMaxUs"], 20)
        self.assertEqual(facts["erasePolicy"]["programSuspendMaxUs"], 15)
        self.assertTrue(facts["completionPolicy"]["dq5HighRequiresToggleRecheck"])
        self.assertEqual(facts["writeTiming"]["bufferProgramAddressToCeSetupErratumMinNs"], 5)
        self.assertEqual(facts["writeTiming"]["bufferProgramErratumIfCeHeldLowStableAddressBits"],
                         "A[max:12]")
        self.assertEqual(facts["operationTiming"]["byteOrWordProgramMaxUs"], 200)
        self.assertEqual(facts["operationTiming"]["chipEraseMaxMs"], 60000)
        self.assertTrue(facts["operationTiming"]["eraseTimesExcludeInternalPreprogramming"])
        self.assertEqual(facts["resetTiming"]["embeddedPulseMinUs"], 10)
        self.assertEqual(facts["resetTiming"]["embeddedReadyMaxUs"], 20)
        high, low = (record["modelVariantFacts"]["EN29GL064" + suffix] for suffix in "HL")
        self.assertEqual(high["protectedByteRangeHex"], ["7F0000", "7FFFFF"])
        self.assertEqual(low["protectedByteRangeHex"], ["000000", "00FFFF"])
        self.assertEqual(high["deviceByteValuesHex"], low["deviceByteValuesHex"])
        self.assertEqual(len(record["documents"]), 5)
        self.assertEqual(record["documents"][0]["version"], "Revision O, July 29, 2016")
        conflicts = {item["field"] for item in record["verification"]["sourceConflicts"]}
        self.assertTrue({"writeBufferCount", "byteCommandAddresses", "statusDq5Recheck",
                         "bufferConfirmAddress", "bgaVccBallMap"} <= conflicts)
        self.assertNotIn("profile", chip)
        self.assertNotIn("timeoutsMs", chip)

    def test_gigadevice_nand_identification_and_read_only_status(self):
        self.assertEqual(self.chips["GD5F2GQ4RBxx"]["idMatch"], [dict(value="C8C2", mask="FFFF")])
        for density in (1, 2):
            for voltage in ("U", "R"):
                model = f"GD5F{density}GQ4{voltage}FxxG"
                with self.subTest(model=model):
                    read_id = self.reviews[model]["protocolFacts"]["readId"]
                    self.assertEqual((read_id["addressBytes"], read_id["dummyBytes"]), (0, 0))
                    self.assertEqual(read_id["wireTransmitHex"], "9F")
                    status = self.chips[model]["statusRegisters"]
                    self.assertEqual(status["registers"][2]["bits"][6], "ECCS2")
                    self.assertEqual([w["command"] for w in status["writeCommands"]], ["1FA0", "1FB0"])
        values = self.reviews["GD5F1GQ4UAY"]["verifiedValues"]
        self.assertNotIn("nandGeometry.oobBytes", values)
        self.assertNotIn("nandEcc.status", values)
        self.assertEqual(self.reviews["GD5F1GQ4UAY"]["protocolFacts"]["readId"]["wireTransmitHex"], "9F00")
        status = self.chips["GD5F1GQ4UAY"]["statusRegisters"]
        self.assertEqual([reg["readCommand"] for reg in status["registers"]], ["0FA0"])
        self.assertEqual(status["writeCommands"], [dict(command="1FA0", registers=[0])])

    def test_gigadevice_nand_cache_addressing_and_ecc_by_revision(self):
        for model in ("GD5F1GQ4UAY", "GD5F2GQ4UAY", "GD5F2GQ4RBxx",
                      *(f"GD5F1GQ4{prefix}Exx{suffix}" for prefix in "UR" for suffix in "GH"),
                      *(f"GD5F{density}GQ4{prefix}FxxG" for density in (1, 2) for prefix in "UR")):
            with self.subTest(model=model):
                record = self.reviews[model]
                facts, values = record["protocolFacts"], record["verifiedValues"]
                self.assertEqual(record["status"], "reviewed" if model == "GD5F2GQ4UAY" else "fields-reviewed")
                normal, fast = facts["cacheRead"]["03"], facts["cacheRead"]["0B"]
                self.assertEqual(fast["dummyBytesAfterColumn"], 1)
                if "FxxG" in model:
                    self.assertEqual(normal, dict(dummyBytesBeforeColumn=1, dummyBytesAfterColumn=0,
                                                  requiredZeroColumnMask="0001"))
                    self.assertEqual(fast["dummyBytesBeforeColumn"], 1)
                    self.assertEqual(values["statusRegisters"]["value"]["registers"][3]["bits"][5:7],
                                     ["DS_IO[0]", "DS_IO[1]"])
                    self.assertIn("4-bit", " ".join(record["remainingFields"]))
                else:
                    self.assertEqual(normal, dict(dummyBytesBeforeColumn=0, dummyBytesAfterColumn=1))
                    if not model.endswith("UAY"):
                        ecc = values["nandEcc.status"]["value"]
                        self.assertEqual(ecc["extendedFeatureAddress"], "F0")
                        self.assertIn("<4", ecc["codes"]["0100"])
                if model == "GD5F1GQ4UAY":
                    early, later = record["documentVariantFacts"]
                    self.assertEqual((early["commandNoteDeviceIdHex"], early["readIdTableHex"]), ("10", "C8F1"))
                    self.assertEqual((early["oobBytes"], later["oobBytes"]), (128, 64))
                    self.assertNotIn("pageReadMaxUs", facts)
                else:
                    self.assertEqual(facts["pageReadMaxUs"], 120 if model.endswith("UAY") else 80)
                    self.assertEqual((facts["pageProgramMaxUs"], facts["blockEraseMaxMs"]), (700, 5))

    def test_gigadevice_nor_exact_status_layouts(self):
        for model in (
            "GD25Q10", "GD25Q20", "GD25Q40", "GD25Q512", "GD25Q80B", "GD25Q16B",
            "GD25Q32B", "GD25Q64B", "GD25Q128B", "GD25Q80", "GD25Q16", "GD25Q128C",
            "GD25LQ128C_1.8V", "GD25LQ256C_1.8V", "GD25LQ64C", "GD25LQ128C",
            "GD25LQ256C", "GD25D80C", "GD25LD80C", "GD25LF80E", "GD25WD80C",
            "GD25VQ16C", "GD25VE32C", "GD25LF128E", "GD25LQ16",
        ):
            with self.subTest(model=model, check="JEDEC response timing"):
                transaction = self.reviews[model]["verifiedValues"]["readId.transaction"]["value"]
                self.assertEqual(transaction["responseStartsAfterOpcodeClocks"], 8)
                self.assertEqual(transaction["wireTransmitHex"], "9F")
        for model in ("GD25Q10", "GD25Q20", "GD25Q40", "GD25Q512", "GD25Q80B", "GD25Q16B", "GD25Q32B", "GD25Q64B", "GD25Q128B", "GD25Q80", "GD25Q16"):
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["idMatch"][0]["value"], self.reviews[model]["verifiedValues"]["idMatch"]["value"][0]["value"])
                self.assertEqual([reg["readCommand"] for reg in chip["statusRegisters"]["registers"]], ["05", "35"])
                self.assertEqual(chip["statusRegisters"]["protocol"], "catalog-status-v1")
        for model in ("GD25LD80C", "GD25WD80C", "GD25D80C"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(len(status["registers"]), 1)
                self.assertEqual(status["registers"][0]["readOnlyMask"], "E3")
        status = self.chips["GD25LF128E"]["statusRegisters"]
        self.assertEqual([w["command"] for w in status["writeCommands"]], ["01", "11"])
        self.assertEqual(status["registers"][2]["bits"][:2], ["DC0", "DC1"])
        self.assertEqual(self.chips["GD25LQ128C"]["statusRegisters"]["regtype"], 2)

    def test_gigadevice_v_series_status_write_width(self):
        for model in ("GD25VE20C", "GD25VQ20C", "GD25VQ40C", "GD25VQ80C", "GD25VE16C"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["source"], "Datasheet")
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
                self.assertEqual(status["registers"][1]["bits"],
                                 ["SRP1", "QE", "LB", "", "", "HPF", "CMP", "SUS"])
                self.assertEqual(status["registers"][1]["readOnlyMask"], "FF")
                write = self.reviews[model]["verifiedValues"]["statusWrite.transaction"]["value"]
                self.assertEqual(write["dataBytes"], 2)
                self.assertEqual(write["singleByteWriteSideEffect"], "Clears CMP and QE to 0")
        status = self.chips["GD25VQ32C"]["statusRegisters"]
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "15"])
        self.assertEqual(status["writeCommands"], [dict(command=op, registers=[i])
                                                   for i, op in enumerate(("01", "31", "11"))])
        self.assertEqual(status["registers"][2]["bits"][4:7], ["HPF", "DRV0", "DRV1"])

    def test_gigadevice_shared_id_status_labels_and_clock(self):
        for model in ("GD25Q128E/GD25B128E/GD25R128E/GD25Q127C",
                      "GD25Q256E/GD25B256E/GD25R256E/GD25Q256D"):
            with self.subTest(model=model):
                record = self.reviews[model]
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertFalse(status["writeCommands"])
                variants = record["modelVariantFields"]["statusBitsLowFirstByModel"]
                self.assertEqual(set(variants), set(model.split("/")))
                for i, register in enumerate(status["registers"]):
                    self.assertEqual(register["readOnlyMask"], "FF")
                    for bit, label in enumerate(register["bits"]):
                        names = {bits[i][bit] for bits in variants.values()}
                        self.assertEqual(label, names.pop() if len(names) == 1 else "")
                facts = record["protocolFacts"]
                self.assertEqual(facts["read03hClockHzFullRange"], min(facts["read03hClockHzByModel"].values()))
        facts = self.reviews["GD25Q16(B)"]["protocolFacts"]
        self.assertEqual(facts["read03hClockHzByModel"], {"GD25Q16": 90000000, "GD25Q16B": 80000000})
        self.assertEqual(self.reviews["GD55B02GE"]["protocolFacts"]["readIdResponseHex"], "C8471CFF")

    def test_atmel_59c_four_bit_opcodes_and_address_widths(self):
        for part, address in (("AT59C11", 6), ("AT59C22", 7), ("AT59C13", 8)):
            for bits in (8, 16):
                model = f"{part}_{bits}bits"
                with self.subTest(model=model):
                    self.assertEqual(self.chips[model]["manufacturer"], "ATMEL")
                    record = self.reviews[model]
                    self.assertEqual(record["status"], "reviewed")
                    facts = record["protocolFacts"]
                    self.assertEqual(facts["opcodeBits"], 4)
                    self.assertEqual(facts["addressBits"], address + (bits == 8))
                    self.assertEqual((facts["readOpcodeBits"], facts["writeOpcodeBits"]), ("10XX", "X1XX"))
                    self.assertEqual(facts["selectedOrganizationPin"], "GND" if bits == 8 else "VCC")

    def test_rohm_eeprom_identity_and_custom_serial_framing(self):
        for model, address_bits, opcodes in (
            ("BR9080_16bits", 9, ("100", "010")),
            ("BR9016_16bits", 10, ("10", "01")),
            ("BR9080F_16bits", 9, ("100", "010")),
            ("BR9016F_16bits", 10, ("10", "01")),
        ):
            with self.subTest(model=model):
                chip = self.chips[model]
                record = self.reviews[model]["verifiedValues"]
                self.assertEqual(chip["geometry"]["pageBytes"], 2)
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertNotIn("profile", chip)
                self.assertEqual(record["writeUnitBytes"]["value"], 2)
                command = record["serialCommandFormat"]["value"]
                self.assertEqual(command["addressBits"], address_bits)
                self.assertEqual((command["READ"]["opcode"], command["WRITE"]["opcode"]), opcodes)
                self.assertEqual(record["programmingRequirements"]["value"]["WCWriteEnableLevel"], 0)
        for model, capacity in (("BR24L02", 256), ("BR24L04", 512)):
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=0))
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertNotIn("i2cRead", chip)
                self.assertNotIn("profile", chip)
                self.assertNotIn("i2cAddressing", self.reviews[model]["verifiedValues"])

    def test_national_and_exel_word_addresses(self):
        for model, words, address, prefix in (
            ("NM93C13_16bits", 16, 6, "XX"), ("NM93C14_16bits", 64, 6, ""),
            ("XL93LC46", 64, 6, ""), ("XL93LC56", 128, 8, "X"), ("XL93LC66", 256, 8, ""),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=2 * words, pageBytes=2))
                self.assertEqual(record["status"], "reviewed")
                facts = record["protocolFacts"]
                self.assertEqual((facts["addressBits"], facts["addressPrefixBits"]), (address, prefix))
                self.assertEqual(facts["writeEnableClocks"], address + 3)
                limits = record["verifiedValues"]["acLimitsByDocument"][0]["limits"]
                if model.startswith("NM"):
                    self.assertEqual((limits[0]["minCsLowNs"], limits[0]["minPollDelayNs"]), (250, 500))
                else:
                    self.assertEqual([limit.get("maxWordWriteMs") for limit in limits], [25, 10, None])

    def test_exel_c_exact_scans_and_word_programming(self):
        for model, words, address_bits, prefix, high_ns, first_printed in (
            ("XL93C46", 64, 6, "", 400, 17),
            ("XL93C56", 128, 8, "X", 250, 51),
            ("XL93C66", 256, 8, "", 250, 89),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=2 * words, pageBytes=2))
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["remainingFields"], [])
                document = record["documents"][0]
                self.assertEqual(document["model"], model)
                self.assertEqual(document["pages"], list(range(1, 10)))
                self.assertEqual(document["pdfToPrintedPages"]["1"], f"2-{first_printed}")
                self.assertEqual(document["pdfToPrintedPages"]["9"], f"2-{first_printed + 8}")
                self.assertEqual("Preliminary" in document["version"], model != "XL93C46")
                values = record["verifiedValues"]
                self.assertEqual(values["voltageOperatingRangeMv"], dict(min=4500, max=5500))
                limits = values["acLimitsByDocument"][0]["limits"][0]
                self.assertEqual(limits["maxClockHz"], 1000000)
                self.assertEqual(limits["minClockHighNs"], high_ns)
                self.assertEqual(limits["minCsLowNs"], 250)
                self.assertEqual(limits["maxWordWriteMs"], 10)
                facts = record["protocolFacts"]
                self.assertEqual((facts["addressBits"], facts["addressPrefixBits"]), (address_bits, prefix))
                self.assertEqual(facts["instructionBits"], address_bits + 3)
                self.assertEqual(facts["writeEnableClocks"], address_bits + 3)
                self.assertEqual(facts["readDataTransition"], "SK rising edge")
                self.assertEqual(facts["minPollDelayNs"], 250)
                self.assertTrue(facts["autoEraseBeforeWrite"])
                self.assertTrue(facts["powerUpWritesDisabled"])
                if model == "XL93C46":
                    self.assertTrue(facts["sequentialRead"]["value"])
                else:
                    self.assertTrue(facts["writeAllRequiresPriorErase"]["value"])
                self.assertNotIn("profile", chip)
                self.assertEqual(record["selectionSettings"]["clockHz"], 0)
        self.assertEqual(self.reviews["XL93C56"]["protocolFacts"]["significantAddressBits"], 7)
        self.assertEqual(
            self.reviews["XL93C66"]["verifiedValues"]["writeInhibitThresholdMv"]["value"],
            dict(min=3750, max=4000),
        )

    def test_oki_serial_command_lengths_and_timing(self):
        for part, capacity, opcode, frequency, cycle in (
            ("MSM16811", 128, 2, 250000, 10), ("MSM16911", 128, 4, 250000, 10),
            ("MSM16912", 256, 4, 1000000, 10), ("MSM16931", 128, 4, 250000, 20),
            ("MSM16951", 128, 4, 700000, 10),
        ):
            for bits in (8, 16):
                model = f"{part}_{bits}bits"
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    self.assertEqual(chip["manufacturer"], "OKI")
                    self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=bits // 8))
                    self.assertNotIn("profile", chip)
                    self.assertEqual(record["status"], "reviewed")
                    facts = record["protocolFacts"]
                    self.assertEqual((facts["maxClockHz"], facts["maxWriteCycleMs"]), (frequency, cycle))
                    address = (capacity * 8 // bits).bit_length() - 1
                    self.assertEqual(facts["writeEnableClocks"], 1 + opcode + address)
                    if opcode == 4:
                        self.assertEqual(facts["writeAllZeroBits"], address - (part == "MSM16912"))
                        self.assertEqual(facts["busyOutputPin"], "RDY/BUSY")

    def test_msm16911_organization_and_program_units(self):
        for model, unit, organization in (
            ("MSM16911_8bits", 1, "128 x 8"),
            ("MSM16911_16bits", 2, "64 x 16"),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=128, pageBytes=unit))
                self.assertEqual(chip["voltageMv"]["selected"], 5000)
                self.assertEqual(chip["idMatch"], [])
                self.assertNotIn("profile", chip)
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["verifiedValues"]["writeUnitBytes"]["value"], unit)
                self.assertEqual(record["verifiedValues"]["organization"]["value"], organization)
                self.assertEqual(record["verifiedValues"]["voltageOperatingRangeMv"]["value"],
                                 dict(min=4500, max=5500))

    def test_distinguish_write_limits_and_unconfirmed_variants(self):
        for model, capacity, page in (("TC9WMB1F", 128, 8), ("TC9WMB2F", 256, 8), ("TC9WMB4F", 512, 16)):
            values = self.reviews[model]["verifiedValues"]
            self.assertEqual(values["voltageReadOperatingRangeMv"]["min"], 1800)
            self.assertEqual(values["voltageWriteOperatingRangeMv"]["min"], 2300)
            self.assertEqual(self.chips[model]["geometry"], dict(capacityBytes=capacity, pageBytes=page))
        self.assertEqual(self.chips["FM24C128L"]["geometry"], dict(capacityBytes=16384, pageBytes=64))
        self.assertEqual(self.chips["M95M01"]["geometry"], dict(capacityBytes=131072, pageBytes=256))
        self.assertEqual(self.chips["AT25DF81A"]["idMatch"][0]["value"], "1F4501")
        self.assertEqual(self.chips["AT25DF81A"]["geometry"]["capacityBytes"], 1048576)
        for model in ("FM24C02", "FM24C04L", "FM24C08", "FM24C32L", "GD25D40", "GD25D80"):
            self.assertEqual(self.reviews[model]["status"], "pending")
            self.assertTrue(self.reviews[model]["candidateModelFacts"])
        for size in (45, 55, 65, 75, 85):
            self.assertEqual(self.reviews[f"AK93C{size}@8"]["status"], "pending")
            self.assertNotIn("verifiedValues", self.reviews[f"AK93C{size}@8"])
            self.assertEqual(self.chips[f"AK93C{size}@16"]["geometry"]["pageBytes"], 2)

    def test_scanned_eeprom_write_units_and_timing(self):
        for model, size in (("HT24C01", 8), ("HT24C02", 8), ("HT24C04", 16)):
            values = self.reviews[model]["verifiedValues"]
            self.assertEqual(values["physicalPageBytes"], dict(value=size, pages=[6]))
            self.assertEqual(values["writeUnitBytes"], dict(value=1, pages=[5]))
        for part in ("TC89101P", "TC89102P"):
            for bits in (8, 16):
                model = f"{part}_{bits}bits"
                chip = self.chips[model]
                self.assertEqual(chip["geometry"]["pageBytes"], bits // 8)
                self.assertNotIn("profile", chip)
                self.assertEqual(self.reviews[model]["verifiedValues"]["programMaxMs"], 20)
        self.assertEqual(self.reviews["ER5911_16bits"]["verifiedValues"]["programPulseMs"]["max"], 75)
        self.assertEqual(self.reviews["ER59256_16bits"]["verifiedValues"]["eraseWritePulseMs"]["max"], 30)
        self.assertTrue(self.reviews["ER59256_16bits"]["protocolFacts"]["eraseBeforeWrite"])

    def test_holtek_exact_c08_c16_addressing_and_wp_table_scope(self):
        for model, capacity, bank_bits, pin_bits, control in (
            ("HT24C08", 1024, 2, 1, "1010 A2 P1 P0 R/W"),
            ("HT24C16", 2048, 3, 0, "1010 P2 P1 P0 R/W"),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=16))
                self.assertEqual(record["documents"][0]["model"], model)
                self.assertIn("31 August 1998", record["documents"][0]["version"])
                self.assertEqual(record["verifiedValues"]["voltageMv.selected"]["value"], 5000)
                self.assertEqual(record["verifiedValues"]["maxClockHz"]["value"], 400000)
                self.assertEqual(record["verifiedValues"]["writeCycleMaxMs"]["value"], 10)
                facts = record["protocolFacts"]
                self.assertEqual(facts["controlByteBits"], control)
                self.assertEqual(facts["wordAddressBytes"], 1)
                self.assertEqual(facts["bankAddressBits"], bank_bits)
                self.assertEqual(facts["pinAddressBits"], pin_bits)
                self.assertEqual(facts["wpHighProtectedBytes"], capacity)
                self.assertEqual(facts["sequentialReadBoundaryBytes"], capacity)
                self.assertEqual(facts["pageWriteRolloverBoundaryBytes"], 16)
                self.assertTrue(facts["ackPollingMayStartImmediately"])
                self.assertNotIn("profile", chip)
        self.assertEqual(self.reviews["HT24C08"]["status"], "reviewed")
        record = self.reviews["HT24C16"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertTrue(record["remainingFields"])
        self.assertEqual(record["documentDiscrepancy"]["wpTableWords"], 256)
        self.assertEqual(record["documentDiscrepancy"]["memoryOrganizationWords"], 2048)

    def test_rohm_base_c02_c04_are_not_signature_series_electrical_limits(self):
        for model, capacity, page, bank_bits, control in (
            ("BR24C02", 256, 4, 0, "1010 A2 A1 A0 R/W"),
            ("BR24C04", 512, 16, 1, "1010 A2 A1 P0 R/W"),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=page))
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["documents"][1]["model"], model)
                self.assertEqual(record["documents"][1]["pageCount"], 13)
                values, facts = record["verifiedValues"], record["protocolFacts"]
                self.assertEqual(values["maxClockHz"]["value"], 100000)
                self.assertEqual(values["voltageWriteOperatingRangeMv"]["value"], dict(min=2700, max=5500))
                self.assertEqual(values["writeCycleMaxMs"]["value"], 25)
                self.assertEqual(facts["writeCycleLimitsBySupply"], [
                    dict(minMv=4500, maxMv=5500, maxWriteCycleMs=10),
                    dict(minMv=2700, maxMv=4500, maxWriteCycleMs=25),
                ])
                self.assertEqual(facts["controlByteBits"], control)
                self.assertEqual(facts["bankAddressBits"], bank_bits)
                self.assertEqual(facts["wordAddressBytes"], 1)
                self.assertEqual(facts["pageWriteBytes"], page)
                self.assertFalse(facts["wpPinPresent"])
                self.assertEqual(facts["testPinRequiredConnection"], "GND")
                self.assertNotIn("ackPolling", facts)
                self.assertEqual(record["relatedSeriesFacts"]["maxClockHz"], 400000)
                self.assertIn(model + "-MN6TP", record["relatedSeriesFacts"]["models"])
                self.assertNotEqual(values["maxClockHz"]["document"], record["relatedSeriesFacts"]["document"])
                self.assertEqual((chip["clockHz"], chip["voltageMv"]["selected"]), (0, 0))
                self.assertNotIn("profile", chip)
        self.assertEqual(self.chips["BR24C01"]["geometry"]["pageBytes"], 0)
        self.assertEqual(self.reviews["BR24C01"]["status"], "fields-reviewed")

    def test_rohm_c32_c64_page_conflict_is_not_inferred(self):
        for model, capacity, bits in (("BR24C32", 4096, 12), ("BR24C64", 8192, 13)):
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(facts["wordAddressBytes"], 2)
                self.assertEqual(facts["wordAddressBits"], bits)
                self.assertEqual(facts["wpHighProtectedBytes"], capacity)
                self.assertFalse(facts["wpMayFloat"])
                self.assertEqual(facts["writeCycleMaxMs"], 10)
                self.assertEqual(facts["maxClockHzBySupply"], [
                    dict(minMv=4500, maxMv=5500, maxClockHz=400000),
                    dict(minMv=2700, maxMv=3300, maxClockHz=100000),
                ])
                self.assertNotIn("ackPolling", facts)
        self.assertEqual(self.chips["BR24C32"]["geometry"]["pageBytes"], 32)
        self.assertEqual(self.reviews["BR24C32"]["status"], "reviewed")
        record = self.reviews["BR24C64"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(self.chips["BR24C64"]["geometry"]["pageBytes"], 0)
        self.assertNotIn("geometry.pageBytes", record["verifiedValues"])
        self.assertNotIn("pageWriteBytes", record["protocolFacts"])
        self.assertEqual(record["documentDiscrepancy"]["featurePageBytes"], 64)
        self.assertEqual(record["documentDiscrepancy"]["pageWriteDescriptionBytes"], 32)

    def test_exact_manufacturer_searches_preserve_unconfirmed_catalog_identity(self):
        for model in (
            "FM24C01", "FM24C02", "FM24C04", "FM24C08", "FM24C16", "FM24C32", "FM24C512",
            "FM24CL08", "FM24CL128", "FM24CL256", "CAT24WC512", "CAT24WC1024", "CAT24C1024",
            "HT24C32", "HT24C64", "HT24C128", "CAT33C201_8bits", "CAT33C201_16bits",
        ):
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["status"], "pending")
                self.assertEqual(record["reviewedFields"], [])
                self.assertTrue(record["sourceAttempts"])
                self.assertFalse(record.get("verifiedValues"))
        self.assertEqual(self.chips["FM24C512"]["manufacturer"], "FAIRCHILD")
        self.assertEqual(self.reviews["FM24C512"]["documents"][0]["publisher"], "Ramtron International")
        for model in ("CAT33C201_8bits", "CAT33C201_16bits"):
            self.assertEqual(self.reviews[model]["documents"][0]["model"], "MSM16931")
            self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 0)

    def test_er5912_organization_and_separate_write(self):
        for bits, address in ((8, 8), (16, 7)):
            model = f"ER5912_{bits}bits"
            chip, record = self.chips[model], self.reviews[model]
            self.assertEqual(chip["manufacturer"], "GENERAL INSTRUMENT")
            self.assertEqual(chip["geometry"], dict(capacityBytes=256, pageBytes=bits // 8))
            self.assertEqual(record["status"], "reviewed")
            facts = record["protocolFacts"]
            self.assertEqual((facts["opcodeBits"], facts["addressBits"]), (4, address))
            self.assertEqual(facts["opcodes"]["program"], "X100")
            self.assertEqual(facts["opcodes"]["write"], "0110")
            self.assertTrue(facts["eraseBeforeWrite"])
            self.assertTrue(facts["programIncludesErase"])

    def test_four_bit_serial_commands_and_external_programming_pulses(self):
        for model, read, write, address in (("ER5911_8bits", "1000", "X100", 7),
                                            ("ER5911_16bits", "1000", "X100", 6),
                                            ("ER59256_16bits", "1000", "0100", 4),
                                            ("NMC9306_16bits", "10XX", "01XX", 4),
                                            ("NMC9307_16bits", "10XX", "01XX", 4)):
            with self.subTest(model=model):
                self.assertEqual(self.reviews[model]["status"], "reviewed")
                facts = self.reviews[model]["protocolFacts"]
                self.assertEqual((facts["opcodeBits"], facts["addressBits"]), (4, address))
                self.assertEqual((facts["readOpcodeBits"], facts["writeOpcodeBits"]), (read, write))
                if model.startswith("ER"):
                    self.assertEqual(self.chips[model]["manufacturer"], "MICROCHIP")
                if model.startswith("ER5911"):
                    self.assertFalse(facts["eraseBeforeWrite"])
                    self.assertNotIn("csLowPulseMs", facts)
                else:
                    self.assertTrue(facts["eraseBeforeWrite"])
                    self.assertEqual(facts["csLowPulseMs"], dict(min=10, max=30))

    def test_rohm_exact_lc_clock_and_word_write_limits(self):
        for model, words, address_bits, prefix, timing_page in (
                ("BR93LC46", 64, 6, "", 5),
                ("BR93LC56", 128, 8, "0", 5),
                ("BR93LC66", 256, 8, "", 6)):
            with self.subTest(model=model):
                row, chip = self.reviews[model], self.chips[model]
                self.assertEqual(row["status"], "reviewed")
                self.assertFalse(row["remainingFields"])
                document = row["documents"][-1]
                self.assertEqual(document["publisher"], "ROHM")
                self.assertEqual(document["model"], model)
                self.assertIn("revision and publication date not printed", document["version"])
                self.assertEqual(document["pages"]["lowVoltageTiming"], [timing_page])
                limits = row["verifiedValues"]["acLimitsByDocument"][0]
                self.assertEqual(limits["document"], document["path"])
                high, low, read = limits["limits"]
                self.assertEqual([entry["maxClockHz"] for entry in (high, low, read)],
                                 [1000000, 250000, 200000])
                self.assertEqual((high["maxWordWriteMs"], low["maxWordWriteMs"]), (10, 25))
                self.assertNotIn("maxWordWriteMs", read)
                self.assertEqual(row["verifiedValues"]["bulkWriteWords"]["value"], words)
                framing = row["verifiedValues"]["readFraming"]["value"]
                self.assertEqual(framing, dict(startBit=1, opcodeBits="10",
                                              addressBits=address_bits, addressPrefixBits=prefix,
                                              dataBits=16, dummyReadBits=1))
                self.assertEqual(chip["geometry"], dict(capacityBytes=words * 2, pageBytes=2))
                self.assertEqual(row["selectionSettings"],
                                 dict(clockHz=chip["clockHz"], supplyMv=5000, idMatch=[]))
                self.assertNotIn("profile", chip)

    def test_atmel_164_324_source_search_retains_exact_model_scope(self):
        for model in ("ATmega164", "ATmega324"):
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                attempts = record["sourceAttempts"]
                summary = next(attempt for attempt in attempts
                               if attempt["url"].endswith("/ATMEGA164PA_AT.pdf"))
                other_model = next(attempt for attempt in attempts
                                   if attempt["url"].endswith("/ATmega/doc2593.pdf"))
                self.assertEqual((summary["version"], summary["pageCount"]),
                                 ("2593AS-AVR-06/05", 23))
                self.assertEqual((other_model["version"], other_model["pageCount"]),
                                 ("2593O-AVR-02/12", 376))
                self.assertIn("exact signature and Flash page size", record["remainingFields"])

    def test_puya_current_source_refresh_keeps_suspend_assignments_unresolved(self):
        refresh = json.loads((ROOT / "datasheets/puya/source-refresh-2026-12-17.json")
                             .read_text(encoding="utf-8"))
        self.assertEqual(refresh["date"], "2026-12-17")
        documents = refresh["documents"]
        self.assertEqual(len(documents), 21)
        self.assertEqual(sum("savedDocument" in document for document in documents), 18)
        models = [model for document in documents for model in document["models"]]
        self.assertEqual(len(models), 35)
        self.assertEqual(len(set(models)), 35)
        for document in documents:
            for model in document["models"]:
                with self.subTest(model=model):
                    record = self.reviews[model]
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertTrue(any("S10 and S15:" in field for field in record["remainingFields"]))
                    self.assertIn(document["url"], [attempt["url"]
                                                   for attempt in record["sourceAttempts"]])
                    if "savedDocument" in document:
                        saved = next(row for row in record["documents"]
                                     if row["path"] == document["savedDocument"])
                        self.assertEqual(document["version"], saved["version"])
                        self.assertEqual(document["pageCount"], saved["pageCount"])
                        self.assertEqual(document["checkedPages"], saved["pages"]["sourceRefreshSuspend"])
                        self.assertTrue(document["checkedPages"])
                        self.assertTrue(all(1 <= page <= document["pageCount"]
                                            for page in document["checkedPages"]))

    def test_zetta_first_generation_feature_registers_and_operation_limits(self):
        for model, identifier, minimum, maximum in (
                ("ZD35Q1GA", "BA71", 2700, 3600),
                ("ZD35M1GA", "BA21", 1700, 1950)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["documents"][0]["pageCount"], 39)
                self.assertEqual(record["verifiedValues"]["idMatch.value"], identifier)
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFF")])
                self.assertEqual(record["verifiedValues"]["voltageOperatingRangeMv"]["value"],
                                 dict(min=minimum, max=maximum))
                status = chip["statusRegisters"]
                self.assertEqual(status["source"], "Datasheet")
                self.assertFalse(status["writeCommands"])
                registers = status["registers"]
                self.assertEqual([register["readCommand"] for register in registers],
                                 ["0FA0", "0FB0", "0FC0"])
                self.assertEqual(registers[2]["bits"],
                                 ["OIP", "WEL", "E_FAIL", "P_FAIL", "ECC_S0", "ECC_S1", "", ""])
                self.assertTrue(all("editableMask" not in register for register in registers))
                driver = record["verifiedValues"]["driverStrength.layout"]["value"]
                self.assertEqual(driver["readCommand"], "0FD0")
                self.assertEqual(driver["bits"], ["", "", "", "", "", "DS_IO0", "DS_IO1", ""])
                facts = record["protocolFacts"]
                self.assertEqual(facts["getFeature"],
                                 dict(opcode="0F", addressBytes=1, dummyBytes=0, dataBytes=1))
                self.assertEqual(facts["maxTimeUs"]["pageProgramWithEcc"], 700)
                self.assertEqual(facts["maxTimeUs"]["blockErase"], 10000)
                self.assertEqual(facts["maxClockHz"], 104000000)
                self.assertEqual(facts["ecc"]["statusCodes"]["11"], "reserved")
                self.assertTrue(any("Metadata1" in field for field in record["remainingFields"]))
                difference = record["documentDiscrepancy"]
                self.assertEqual(difference["pages"], [29])
                self.assertEqual((difference["proseBytes"], difference["tableBytes"]), (4, 2))
                image = ROOT / difference["image"]
                self.assertTrue(image.is_file())
                self.assertLess(image.stat().st_size, 1048576)
                self.assertNotIn("profile", chip)
                self.assertNotIn("nand", chip)

    def test_zetta_first_generation_two_gbit_geometry_and_source_scope(self):
        for model, identifier in (("ZD35Q2GA", "BA72"), ("ZD35M2GA", "BA22")):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(chip["geometry"], dict(capacityBytes=268435456, pageBytes=2048))
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFF")])
                document = record["documents"][0]
                self.assertEqual(document["path"], "datasheets/zetta/ZD35X2GAXXX-revA-SPI.pdf")
                self.assertEqual(document["pageCount"], 39)
                self.assertFalse(chip["statusRegisters"]["writeCommands"])
                self.assertEqual([row["readCommand"] for row in chip["statusRegisters"]["registers"]],
                                 ["0FA0", "0FB0", "0FC0"])
                facts = record["protocolFacts"]
                self.assertEqual((facts["blockCount"], facts["pagesPerBlock"]), (2048, 64))
                self.assertEqual(facts["maxTimeUs"]["pageReadWithEcc"], 90)
                self.assertEqual(facts["maxTimeUs"]["pageProgramWithEcc"], 700)
                self.assertEqual(facts["badBlocks"]["minimumValidBlocks"], 2008)
                self.assertEqual(facts["badBlocks"]["maximumValidBlocks"], 2048)
                differences = record["documentDiscrepancies"]
                self.assertEqual([difference["pages"] for difference in differences], [[29], [26]])
                self.assertEqual(differences[1]["listedRegions"], ["lower 1/2 locked", "Block0"])
                self.assertTrue(any("BP=110, INV=1, CMP=1" in field
                                    for field in record["remainingFields"]))
                for difference in differences:
                    self.assertEqual(difference["document"], document["path"])
                    image = ROOT / difference["image"]
                    self.assertTrue(image.is_file())
                    self.assertLess(image.stat().st_size, 1048576)
                self.assertNotIn("profile", chip)
                self.assertNotIn("nand", chip)

    def test_historical_winbond_selection_guide_scope(self):
        for model in ("W25Q20NE", "W25Q40NE", "W25Q80NE", "W25M641AV", "W25M641AV_DIE1"):
            record = self.reviews[model]
            self.assertEqual(record["status"], "fields-reviewed")
            self.assertNotIn("idMatch", record["reviewedFields"])
            self.assertEqual(record["verifiedValues"]["maxClockHz"], 104000000)
            if model.startswith("W25Q"):
                self.assertEqual(record["verifiedValues"]["voltageMv.operatingRange"], dict(min=1140, max=1300))
        self.assertNotIn("geometry.pageBytes", self.reviews["W25M641AV"]["verifiedValues"])
        nand = self.reviews["W25M641AV_DIE1"]["verifiedValues"]
        self.assertEqual((nand["geometry.pageBytes"], nand["spareBytesPerPage"]), (2048, 64))
        self.assertEqual(self.reviews["W25Q80_1.2V"]["status"], "pending")

    def test_microwire_manufacturers_and_address_frames(self):
        for code, capacity, width in (("06", 32, 6), ("46", 128, 6), ("56", 256, 8),
                                      ("66", 512, 8), ("76", 1024, 10), ("86", 2048, 10)):
            model = "M93C" + code
            with self.subTest(model=model):
                chip = self.chips[model]
                self.assertEqual(chip["manufacturer"], "ST")
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=0))
                self.assertEqual(self.reviews[model]["protocolFacts"]["writeAddressBitsByOrganization"],
                                 {"8": width + 1, "16": width})
            if code == "06":
                continue
            for bits in (8, 16):
                model = f"93LC{code}@{bits}"
                with self.subTest(model=model):
                    chip = self.chips[model]
                    self.assertEqual(chip["manufacturer"], "MICROCHIP")
                    self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=bits // 8))
                    self.assertEqual(self.reviews[model]["protocolFacts"]["addressBits"], width + (bits == 8))
                    self.assertNotIn("profile", chip)
        self.assertEqual(self.reviews["93C46"]["verifiedValues"]["clockHz.maximum"], 2000000)
        self.assertEqual(self.reviews["M93C06"]["protocolFacts"]["addressPrefixBits"], "XX")
        self.assertEqual(self.reviews["93C06"]["protocolFacts"]["addressPrefixBits"], "00")
        for family, write_ms in (("93AA", 6), ("93LC", 6), ("93C", 2)):
            for suffix, width in (("A", 7), ("B", 6)):
                record = self.reviews[family + "46" + suffix]
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["verifiedValues"]["writeCycleMaximumMs"], write_ms)
                self.assertEqual(record["verifiedValues"]["clockHz.maximum"], 2000000)
                self.assertEqual(record["protocolFacts"]["addressBits"], width)
        for code, width in (("56", 9), ("57", 8)):
            self.assertEqual(self.reviews[f"93C{code}_8bits"]["protocolFacts"]["addressBits"], width)
            self.assertEqual(self.reviews[f"AT93C{code}"]["protocolFacts"]["writeAddressBitsByOrganization"]["8"], width)

    def test_fixed_and_selectable_microwire_word_sizes(self):
        for model, words in (("NMC9307_16bits", 16), ("M6M80011_16bits", 64),
                             ("M6M80021_16bits", 128), ("M6M80041_16bits", 256)):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"], dict(capacityBytes=words * 2, pageBytes=2))
                self.assertEqual(self.reviews[model]["verifiedValues"]["memoryOrganization"],
                                 dict(wordCount=words, wordBits=16))
        for model in ("AT93C46", "AT93C56", "AT93C57", "AT93C66", "93C56", "93C66", "93C76", "93C86"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 0)
                self.assertEqual(self.reviews[model]["verifiedValues"]["writeUnitBytesByWordBits"], {"8": 1, "16": 2})

    def test_m34e02_spd_and_w29c040_package(self):
        chip = self.chips["M34E02"]
        self.assertEqual(chip["bus"], "I2C_SPD")
        self.assertEqual(chip["geometry"], dict(capacityBytes=256, pageBytes=16))
        values = self.reviews["M34E02"]["verifiedValues"]
        self.assertEqual(values["voltageMv.operatingRange"], dict(min=1700, max=3600))
        self.assertEqual(values["protection"]["lengthBytes"], 128)
        self.assertNotIn("i2cRead", chip)
        self.assertEqual(self.reviews["W29C040/P"]["verifiedValues"]["ordering.W29C040P"], "32-pin PLCC")
        self.assertEqual(self.chips["W29C040/P"]["geometry"], dict(capacityBytes=524288, pageBytes=256))

    def test_saifun_spi_eeprom_status_and_supply_variants(self):
        for density, capacity in (("512", 65536), ("1024", 131072)):
            for suffix in ("", "H", "L"):
                model = "SA25C" + density + suffix
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=128))
                    self.assertEqual(chip["voltageMv"]["selected"], 0)
                    self.assertEqual(chip["idMatch"], [])
                    self.assertNotIn("profile", chip)
                    self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"],
                                     ["/RDY", "WEN", "BP0", "BP1", "", "", "", "WPBEN"])
                    self.assertEqual(record["status"], "reviewed")
                    self.assertEqual(record["protocolFacts"]["addressBytes"], 3 if capacity == 131072 else 2)
                    self.assertEqual(record["protocolFacts"]["maxWriteCycleMs"], 10)
                    self.assertEqual(record["verifiedValues"]["geometry.pageBytes"]["value"], 128)
                    if suffix:
                        supply = dict(min=4500, max=5500) if suffix == "H" else dict(min=2700, max=3600)
                        self.assertEqual(record["verifiedValues"]["voltageOperatingRangeMv"]["value"], supply)
                    else:
                        self.assertNotIn("voltageOperatingRangeMv", record["verifiedValues"])
                        self.assertIn("voltageVariantsMv", record["verifiedValues"])

    def test_winbond_stacked_nor_status_definitions(self):
        for model in ("W25Q01JV", "W35T02NW"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual(status["source"], "Datasheet")
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all(r["readOnlyMask"] == "FF" and r["editableMask"] == "00"
                                    for r in status["registers"]))
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertNotIn("profile", chip)
        status = self.chips["W35T02NW"]["statusRegisters"]
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "70"])
        self.assertEqual(status["registers"][0]["bits"],
                         ["BUSY", "WEL", "BP0", "BP1", "BP2", "BP3", "TB", "SRP"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["AMF", "PMAF", "PSF", "CRCTF", "PF", "EF", "ESF", "RF"])
        transaction = self.reviews["W35T02NW"]["verifiedValues"]["readId.transaction"]["value"]
        self.assertEqual(transaction["responsePrefixHex"], "EF5B1C02")
        self.assertEqual(transaction["responseLength"], 6)
        self.assertEqual(transaction["configurationByMode"], dict(extendedSpi="00", octalDdr="04"))

    def test_spd_permanent_protection_and_clear_commands(self):
        for model, manufacturer, reversible in (("AT34C02", "ATMEL", False), ("AT34C04", "ATMEL", True),
                                                ("M34E02", "ST", True), ("M34E04", "ST", True)):
            chip = self.chips[model]
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(chip["manufacturer"], manufacturer)
            self.assertEqual(facts["reversibleProtection"], reversible)
            self.assertEqual(facts["permanentProtection"], model.endswith("02"))
            if reversible:
                self.assertEqual(chip["features"]["i2c"]["protection"], "spd-reversible")
                self.assertEqual(facts["clearCommand8Bit"], "66")
            else:
                self.assertNotIn("features", chip)
                self.assertNotIn("clearCommand8Bit", facts)
                self.assertEqual(facts["softwareProtectionBytes"], 128)
        self.assertEqual(self.reviews["M34E02"]["protocolFacts"]["clearPinLevels"],
                         dict(E2="VSS", E1="VCC", E0="VHV"))

    def test_seiko_bank_bits_page_limits_and_spd(self):
        for model, bank, clock in (("S-24C02D", 0, 1000000), ("S-24C04D", 1, 1000000),
                                   ("S-24C08C", 2, 400000), ("S-24C16C", 3, 400000),
                                   ("S-24C128C", 0, 400000), ("S-24C256C", 0, 1000000),
                                   ("S-24CM01C", 1, 1000000)):
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual((facts["bankAddressBits"], facts["maxClockHz"]), (bank, clock))
            self.assertEqual(facts["wpHighProtectedBytes"], self.chips[model]["geometry"]["capacityBytes"])
        self.assertEqual(self.reviews["S-24CM01C"]["protocolFacts"]["pageWriteBytes"], 256)
        for model in ("S-34C02B", "S-34C04A"):
            chip = self.chips[model]
            self.assertEqual(chip["bus"], "I2C_SPD")
            self.assertEqual(chip["features"]["i2c"], dict(byteReadWrite=True, address=True))
            self.assertEqual(chip["geometry"]["pageBytes"], 16)
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(facts["sequentialReadBoundaryBytes"], 256)
            self.assertEqual(facts["pageWriteBytes"], 16)
        commands = self.reviews["S-34C04A"]["protocolFacts"]["commandBytes"]
        self.assertEqual((commands["SPA0"], commands["SPA1"], commands["RPA"]), ("6C", "6E", "6D"))

    def test_at24c_address_pins_write_protection_and_timing(self):
        for density in (32, 64):
            for suffix in ("", "A", "B"):
                model = f"AT24C{density}{suffix}"
                facts = self.reviews[model]["protocolFacts"]
                capacity = self.chips[model]["geometry"]["capacityBytes"]
                self.assertEqual(facts["wpHighProtectedBytes"], capacity if suffix == "A" else capacity // 4)
                self.assertEqual(facts["writeCycleMaxMs"], 5 if suffix else 20)
        for density in (128, 256, 512, 1024):
            for suffix in ("", "B"):
                model = f"AT24C{density}{suffix}"
                facts = self.reviews[model]["protocolFacts"]
                bank = int(density == 1024)
                self.assertEqual(facts["bankAddressBits"], bank)
                self.assertEqual(facts["pinAddressBits"], (3 if suffix else 2) - bank)
                self.assertEqual(facts["writeCycleMaxMs"], 5 if suffix else 10 if bank else 20)
        self.assertEqual(self.reviews["AT24C1024"]["protocolFacts"]["controlByteBits"], "1010 0 A1 P0 R/W")
        self.assertEqual(self.reviews["AT24C1024B"]["protocolFacts"]["controlByteBits"], "1010 A2 A1 P0 R/W")
        for model in ("AT24C02D", "AT24C04B", "AT24C08B"):
            self.assertEqual(self.reviews[model]["protocolFacts"]["sot23AddressPinBits"], 0)

    def test_atmel_i2c_model_specific_supply_and_protection(self):
        for model, capacity, page in (
            ("AT24C01B", 128, 8), ("AT24C02A", 256, 8), ("AT24C02D", 256, 8),
            ("AT24C04A", 512, 16), ("AT34C04", 512, 16), ("AT24C08", 1024, 16),
            ("AT24C16", 2048, 16), ("AT24C32A", 4096, 32), ("AT24C64A", 8192, 32),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=page))
                self.assertEqual(record["status"], "reviewed")
                self.assertNotIn("profile", chip)
                self.assertNotIn("i2cRead", chip)
        for model in ("AT24C02D", "AT34C04"):
            self.assertEqual(self.chips[model]["voltageMv"]["selected"], 0)
        spd = self.chips["AT34C04"]
        self.assertEqual(spd["key"], "i2c-spd-at34c04")
        self.assertEqual(spd["bus"], "I2C_SPD")
        self.assertEqual(spd["features"]["i2c"]["protection"], "spd-reversible")
        self.assertEqual(sum(c["model"] == "AT34C04" for c in self.catalog["chips"]), 1)
        self.assertIn(dict(key="i2c-eeprom-at34c04", retainedKey="i2c-spd-at34c04"),
                      self.review["mergedEntries"])
        for model, start in (("AT24C02A", 128), ("AT24C04A", 256), ("AT24C16", 1024)):
            self.assertEqual(self.reviews[model]["verifiedValues"]["writeProtection"]["value"]["protectedStartByte"], start)
        self.assertEqual(self.reviews["AT24C08"]["verifiedValues"]["writeProtection"]["value"]["high"],
                         "normal read/write operations; no array write protection")
        pages = self.reviews["AT34C04"]["verifiedValues"]["pageSelection"]["value"]
        self.assertEqual((pages["lowerHalfCommand8Bit"], pages["upperHalfCommand8Bit"]), ("6C", "6E"))

    def test_macronix_grouped_model_facts_remain_distinct(self):
        model = "MX25L1605D/MX25L1608D/MX25L1673E"
        chip, record = self.chips[model], self.reviews[model]
        self.assertEqual(chip["idMatch"], [dict(value="C22015", mask="FFFFFF"),
                                           dict(value="C22415", mask="FFFFFF")])
        self.assertNotIn("idMatch", record["verifiedValues"])
        self.assertEqual(record["modelVariantFacts"]["MX25L1673E"]["facts"]["idMatch"]["value"],
                         [dict(value="C22415", mask="FFFFFF")])
        self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"][6], "")
        self.assertEqual(chip["statusRegisters"]["protocol"], "datasheet-only")
        self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
        model = "MX25L3205(A)"
        self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][6], "Program/erase error")
        model = "MX25U12835F/MX25U12873F"
        self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][7], "")
        self.assertEqual(self.reviews[model]["modelVariantFacts"]["MX25U12873F"]["sr1Details"]["bit6"]["fixedValue"], 1)
        model = "MX25L3233F/MX25L3273E"
        values = self.reviews[model]["modelVariantFacts"]
        self.assertEqual(values["MX25L3233F"]["facts"]["voltageOperatingRangeMv"]["value"], dict(min=2650, max=3600))
        self.assertEqual(values["MX25L3273E"]["facts"]["voltageOperatingRangeMv"]["value"], dict(min=2700, max=3600))

    def test_cypress_fram_ordering_codes_and_wire_identifiers(self):
        models = ["FM25V20", "CY15B104Q-PZXI", "CY15B104QSN", "CY15V104QSN",
                  "CY15B104QN-20LPXC", "CY15B104QN-20LPXI", "CY15B104QN-50LPXI",
                  "CY15V104QN-50SXI", "CY15V104QN-20LPXC", "CY15V104QN-20LPXI"]
        models += [f"CY15{voltage}{density}QI-20LPX{grade}"
                   for voltage in ("B", "V") for density in (104, 108) for grade in ("C", "I")]
        for model in models:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["bus"], "SPI_FRAM")
                self.assertEqual(chip["geometry"]["pageBytes"], 1)
                self.assertNotIn("profile", chip)
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["verifiedValues"]["writeBehavior"]["value"]["writeUnitBytes"], 1)
        for model, suffix, length in (("FM25V01A", "2108", 2), ("FM25V02", "2200", 2),
                                      ("FM25V05", "2300", 2), ("FM25V10", "2400", 3),
                                      ("FM25VN10", "2401", 3), ("FM25V20", "2500", 3),
                                      ("CY15B102Q", "25C8", 3), ("CY15B104Q", "2608", 3),
                                      ("CY15B104Q-PZXI", "2608", 3)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "reviewed")
                facts = record["protocolFacts"]
                self.assertEqual((facts["readCommandPattern"], facts["writeCommandPattern"]), ("03", "02"))
                self.assertEqual((facts["fastReadCommand"], facts["fastReadDummyBytes"]), ("0B", 1))
                self.assertEqual(facts["addressBytes"], length)
                self.assertEqual(1 << facts["significantAddressBits"], chip["geometry"]["capacityBytes"])
                self.assertEqual(chip["geometry"]["pageBytes"], 1)
                self.assertEqual(facts["maxClockHz"], 25000000 if model == "CY15B102Q" else 40000000)
                response = "7F" * 6 + "C2" + suffix
                self.assertEqual(facts["readId"], dict(command="9F", responseHex=response))
                self.assertEqual(chip["idMatch"], [dict(value=response, mask="FF" * 9)])
        self.assertEqual(set(self.reviews["FM25V20"]["orderingIdentity"]["matchingOrderingCodes"]),
                         {"FM25V20-G", "FM25V20-GTR", "FM25V20-DG", "FM25V20-DGTR"})
        for model, identifier in (
            ("CY15B104QSN", "5051820600000000"),
            ("CY15V104QSN", "5051800600000000"),
        ):
            self.assertEqual(self.chips[model]["idMatch"],
                             [dict(value=identifier, mask="FF" * (len(identifier) // 2))])
        for model in ("CY15B104QSN", "CY15V104QSN"):
            self.assertEqual([r["readCommand"] for r in self.chips[model]["statusRegisters"]["registers"]], ["05", "07"])
            self.assertEqual(self.chips[model]["statusRegisters"]["writeCommands"], [])
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual(facts["zeroLatencyReadMaxHz"], 50_000_000)
            self.assertFalse(facts["welClearedAfterMemoryWrite"])

    def test_excelon_qn_qi_id_bytes_are_transmitted_low_byte_first(self):
        models = [model for model in self.chips if model.startswith(("CY15B", "CY15V"))
                  and ("QN-" in model or "QI-" in model)]
        self.assertEqual(len(models), 23)
        for model in models:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "reviewed")
                values, facts = record["verifiedValues"], record["protocolFacts"]
                table_id = values["deviceId.documentHex"]["value"]
                self.assertTrue(table_id.startswith("7F" * 6 + "C2"))
                response = bytes.fromhex(table_id)[::-1].hex().upper()
                self.assertEqual(chip["idMatch"], [dict(value=response, mask="FF" * 9)])
                self.assertEqual(values["readId.sourceByteOrder"]["value"]["wireResponseHex"], response)
                self.assertEqual(facts["readId"], dict(command="9F", responseHex=response))
                self.assertEqual(facts["addressBytes"], 3)
                self.assertEqual(1 << facts["significantAddressBits"], chip["geometry"]["capacityBytes"])
                self.assertEqual(chip["geometry"]["pageBytes"], 1)
                self.assertEqual(facts["readMaxClockHz"], min(facts["maxClockHz"], 40_000_000))
                self.assertTrue(facts["welClearedAfterMemoryWrite"])
        for model, prefix in (("CY15B104QN-50SXA", "402CC2"), ("CY15B104QN-20LPXI", "012CC2"),
                              ("CY15V108QI-20LPXC", "A52FC2"), ("CY15B102QN-50SXE", "602AC2")):
            self.assertEqual(self.chips[model]["idMatch"][0]["value"], prefix + "7F" * 6)

    def test_cypress_automotive_fram_ordering_and_erratum(self):
        record = self.reviews["CY15B128Q"]
        self.assertEqual(record["status"], "reviewed")
        self.assertEqual(record["protocolFacts"]["maxClockHz"], 33_000_000)
        self.assertEqual(record["verifiedValues"]["voltageMv.operatingRange"], dict(min=2700, max=3600))
        self.assertEqual(self.chips["CY15B128Q"]["idMatch"][0]["value"], "7F" * 6 + "C221C8")
        self.assertEqual(record["protocolFacts"]["otherVariant"]["responseHex"], "7F" * 6 + "C22188")
        for model, first in (("CY15E004Q", 14), ("CY15E016Q", 15), ("CY15E064Q", 4)):
            record = self.reviews[model]
            self.assertEqual(record["status"], "fields-reviewed")
            self.assertEqual(record["protocolFacts"]["unlabeledClockMaximaMHz"], [first, 16])
        erratum = self.reviews["CY15E004Q"]["protocolFacts"]["writeEnableErratum"]
        self.assertEqual(erratum["addressRangeInclusive"], [0x100, 0x1FF])
        self.assertEqual(erratum["writeDisableAfterWrite"], "04")

    def test_atmel_spi_eeprom_revision_b_and_unsuffixed_512(self):
        for model, capacity, page, address_bits in (
            ("AT25080B", 1024, 32, 10), ("AT25160B", 2048, 32, 11),
            ("AT25320B", 4096, 32, 12), ("AT25640B", 8192, 32, 13),
            ("AT25128B", 16384, 64, 14), ("AT25256B", 32768, 64, 15),
            ("AT25512", 65536, 128, 16),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=page))
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertEqual(chip["idMatch"], [])
                self.assertNotIn("profile", chip)
                self.assertEqual(chip["statusRegisters"]["source"], "Datasheet")
                self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"][2:],
                                 ["BP0", "BP1", "", "", "", "WPEN"])
                self.assertEqual(record["status"], "reviewed")
                addressing = record["verifiedValues"]["memoryAddressing"]["value"]
                self.assertEqual(addressing, dict(addressBytes=2, significantAddressBits=address_bits))

    def test_atmel_spi_eeprom_page_only_and_revision_limits(self):
        for model in ("AT25HP256", "AT25HP512"):
            facts = self.reviews[model]["protocolFacts"]
            self.assertFalse(facts["byteWrite"])
            self.assertEqual((facts["minimumWriteBytes"], facts["maximumWriteBytes"]), (128, 128))
        self.assertEqual(self.chips["AT25040-x"]["statusRegisters"]["registers"][0]["bits"][7], "")
        for model in ("AT25080-x", "AT25128-x", "AT25512-x"):
            self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][7], "WPEN")
        limits = self.reviews["AT25080-x"]["protocolFacts"]["acLimits"]
        self.assertEqual([(v["maxClockHz"], v["maxWriteCycleMs"]) for v in limits],
                         [(500000, 20), (5000000, 5), (5000000, 5)])

    def test_atmel_automotive_grade_limits_are_not_industrial_limits(self):
        for model in ("AT25320B", "AT25640B"):
            values = self.reviews[model]["verifiedValues"]
            self.assertNotIn("voltageOperatingRangeMv", values)
            limits = values["voltageByGradeMv"]
            self.assertEqual(limits["pages"], [1, 7])
            self.assertEqual(limits["value"]["1"], dict(min=2500, max=5500))
            for grade in ("2", "3"):
                self.assertEqual(limits["value"][grade], dict(min=1700, max=5500))
            self.assertEqual(values["memoryAddressing"]["pages"], [11])
            self.assertEqual(values["instructionOpcodes"]["pages"], [9])
            self.assertEqual(values["maxClockHz"]["value"], 5000000)
            self.assertEqual(values["statusRegisters.layout"]["value"], self.chips[model]["statusRegisters"])

    def test_winbond_legacy_single_status_and_rv_revision(self):
        for model, identifier in (("W25X32AV", "EF3016"), ("W25D10", "EF3011"),
                                  ("W25D20", "EF3012"), ("W25D40", "EF3013"),
                                  ("W25D80", "EF3014")):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertEqual(len(status["registers"]), 1)
                self.assertEqual(status["registers"][0]["bits"],
                                 ["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "", "SRP"])
                self.assertEqual(status["registers"][0]["editableMask"], "1C")
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])
                self.assertEqual(record["status"], "reviewed")
        chip, record = self.chips["W25Q80RV"], self.reviews["W25Q80RV"]
        status = chip["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "15"])
        self.assertEqual(status["registers"][1]["bits"][2], "LB0")
        self.assertEqual(status["registers"][2]["bits"], ["", "", "", "", "", "DRV0", "DRV1", ""])
        self.assertIn("-JQ", record["verifiedValues"]["statusRegisters"]["value"]["fixedQeCondition"])
        for model, member, voltage, identifier, unconfirmed in (
                ("W25Q32BV/W25Q32CV/W25Q32DV", "W25Q32BV", (2700, 3600), "EF4016",
                 ["W25Q32CV", "W25Q32DV"]),
                ("W25Q32BW/W25Q32CW/W25Q32DW", "W25Q32DW", (1700, 1950), "EF6016",
                 ["W25Q32BW", "W25Q32CW"])):
            record = self.reviews[model]
            self.assertEqual(record["status"], "pending")
            self.assertEqual(list(record["modelVariantFacts"]), [member])
            self.assertNotIn("geometry.capacityBytes", record["reviewedFields"])
            facts = record["modelVariantFacts"][member]["facts"]
            self.assertEqual(facts["geometry.capacityBytes"]["value"], 4194304)
            self.assertEqual(facts["geometry.pageBytes"]["value"], 256)
            self.assertEqual((facts["operatingVoltageRangeMv"]["value"]["min"],
                              facts["operatingVoltageRangeMv"]["value"]["max"]), voltage)
            self.assertEqual(facts["readId"]["value"]["responseBytes"], identifier)
            self.assertEqual(record["unconfirmedComponents"], unconfirmed)
            self.assertNotIn("Exact model/suffix datasheet not obtained; ID, geometry, voltage and status unverified",
                             record["remainingFields"])

    def test_st_m29f002_original_revision_commands_and_reset_variants(self):
        for model, device, sizes in (
            ("M29F002B", "34", [16384, 8192, 8192, 32768, 65536, 65536, 65536]),
            ("M29F002T/NT", "B0", [65536, 65536, 65536, 32768, 8192, 8192, 16384]),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=262144, pageBytes=1))
                self.assertEqual(chip["bus"], "PARALLEL")
                self.assertEqual(chip["idMatch"], [dict(value="2000" + device, mask="FFFFFF")])
                self.assertNotIn("profile", chip)
                self.assertEqual(record["status"], "fields-reviewed")
                facts = record["protocolFacts"]
                self.assertEqual(facts["commands"]["program"],
                                 [["555", "AA"], ["AAA", "55"], ["555", "A0"], ["PA", "PD"]])
                self.assertTrue(facts["commands"]["unlockBypass20Reserved"])
                self.assertEqual(facts["eraseGeometry"]["blockBytesAscending"], sizes)
                self.assertEqual(facts["erasePolicy"]["blockSelectionWindowUs"], {"min": 50, "max": 120})
                self.assertEqual(facts["operationTiming"]["table17ByteProgramMaxUs"], 2400)
                self.assertEqual(facts["writeTiming"]["writeEnableControlled"]["dataHoldMinNs"], 0)
                self.assertEqual(facts["writeTiming"]["chipEnableControlled"]["dataHoldMinNs"], 5)
                self.assertFalse(facts["protection"]["inSystemTechniqueDocumented"])
                self.assertEqual(len(record["remainingFields"]), 1)
        self.assertEqual(self.reviews["M29F002T/NT"]["verifiedValues"]["modelComponents"]["value"],
                         ["M29F002T", "M29F002NT"])
        variants = self.reviews["M29F002T/NT"]["protocolFacts"]["variantCapabilities"]
        self.assertTrue(variants["M29F002T"]["hardwareReset"])
        self.assertFalse(variants["M29F002NT"]["hardwareReset"])
        self.assertFalse(variants["M29F002NT"]["temporaryUnprotection"])

    def test_st_m29w512b_bulk_erase_and_unlock_bypass(self):
        chip, record = self.chips["M29W512B"], self.reviews["M29W512B"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=65536, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="200027", mask="FFFFFF")])
        self.assertEqual(chip["clockHz"], 0)
        self.assertNotIn("profile", chip)
        facts = record["protocolFacts"]
        self.assertEqual(facts["eraseGeometry"], dict(kind="bulk", eraseBytes=65536, pages=[1, 5, 6]))
        self.assertEqual(facts["commands"]["program"],
                         [["555", "AA"], ["2AA", "55"], ["555", "A0"], ["PA", "PD"]])
        self.assertEqual(facts["commands"]["unlockBypassReset"], [["X", "90"], ["X", "00"]])
        self.assertFalse(facts["programPolicy"]["suspendSupported"])
        self.assertEqual(facts["operationTiming"]["chipEraseMaxMs"], 6000)
        self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 200)
        self.assertEqual(facts["status"]["errorMask"], "20")
        self.assertTrue(facts["status"]["recheckCompletionAfterErrorBit"])
        self.assertEqual(record["verifiedValues"]["speedGradeSupplyRangeMv"]["55"],
                         dict(min=3000, max=3600))
        self.assertEqual(record["status"], "reviewed")
        self.assertEqual(record["remainingFields"], [])

    def test_st_m29f040b_five_volt_timing_and_protection(self):
        chip, record = self.chips["M29F040B"], self.reviews["M29F040B"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="2000E2", mask="FFFFFF")])
        self.assertNotIn("profile", chip)
        facts = record["protocolFacts"]
        self.assertEqual(facts["identification"]["hardwareSignature"]["deviceA0Level"], "high")
        self.assertEqual(facts["electrical"]["supplyOperatingRangeMv"], dict(min=4500, max=5500))
        self.assertEqual(facts["protection"]["lowSupplyWriteLockoutMv"], dict(min=3200, max=4200))
        self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 150)
        self.assertEqual(facts["operationTiming"]["chipEraseMaxMs"], 20000)
        self.assertEqual(facts["operationTiming"]["blockEraseMaxMs"], 4000)
        self.assertEqual(facts["readTiming"]["tableColumns"], ["45", "55", "70 / 90"])
        self.assertEqual(facts["writeTiming"]["enableHighPulseMinNs"], [20, 20, 20])
        self.assertEqual(record["verifiedValues"]["orderingScheme"]["packageCodes"]["P"], "PDIP32")
        self.assertEqual(record["status"], "reviewed")
        self.assertEqual(record["remainingFields"], [])

    def test_st_m29f400b_byte_word_addresses_and_boot_geometry(self):
        for suffix, device, sizes in (
            ("BB", "D6", [16384, 8192, 8192, 32768] + [65536] * 7),
            ("BT", "D5", [65536] * 7 + [32768, 8192, 8192, 16384]),
        ):
            with self.subTest(suffix=suffix):
                chip, record = self.chips["M29F400" + suffix], self.reviews["M29F400" + suffix]
                self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=0))
                self.assertEqual(chip["idMatch"], [dict(value="2000" + device, mask="FFFFFF")])
                facts = record["protocolFacts"]
                self.assertEqual(facts["eraseGeometry"]["blockBytesAscending"], sizes)
                self.assertEqual(facts["commandsByBusWidth"]["8"]["program"][:3],
                                 [["AAA", "AA"], ["555", "55"], ["AAA", "A0"]])
                self.assertEqual(facts["commandsByBusWidth"]["16"]["program"][:3],
                                 [["555", "AA"], ["2AA", "55"], ["555", "A0"]])
                self.assertEqual(facts["programPolicy"]["unitBytesByBusWidth"], {"8": 1, "16": 2})
                self.assertEqual(facts["reset"]["pulseLowMinNs"], 500)
                self.assertEqual(facts["reset"]["lowToReadModeMaxUs"], 10)
                self.assertEqual(facts["operationTiming"]["chipProgramWordMaxMs"], 9000)
                procedure = facts["protection"]["programmerProcedure"]
                self.assertTrue(procedure["inSystemTechniqueAvailable"])
                self.assertTrue(procedure["temporaryUnprotectionAvailable"])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(len(record["remainingFields"]), 1)
                self.assertIsNone(record["selectionSettings"]["busWidthBits"])

    def test_st_m29w_uniform_blocks_and_protection_status(self):
        for model, capacity, block_size, erase_ms in (
            ("M29W010B", 131072, 16384, 9000), ("M29W040B", 524288, 65536, 35000),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=1))
                self.assertEqual(chip["clockHz"], 0)
                self.assertNotIn("profile", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["eraseGeometry"]["blockCount"], 8)
                self.assertEqual(facts["eraseGeometry"]["blockBytes"], block_size)
                self.assertEqual(facts["commands"]["blockErase"][-1], ["BA", "30"])
                self.assertEqual(facts["commands"]["eraseResume"], [["X", "30"]])
                self.assertEqual(facts["protection"]["autoSelectAddressLowBits"], "2")
                self.assertEqual(facts["protection"]["protectedResponseHex"], "01")
                self.assertTrue(facts["protection"]["protectedProgramIgnoredWithoutError"])
                self.assertEqual(facts["operationTiming"]["chipEraseMaxMs"], erase_ms)
                self.assertEqual(facts["erasePolicy"]["additionalBlockWindowUs"], 50)
                self.assertEqual(facts["erasePolicy"]["suspendMaxUs"], 15)
                self.assertEqual(facts["status"]["eraseTimerMask"], "08")
                self.assertEqual(facts["status"]["alternativeToggleMask"], "04")
                procedure = facts["protection"]["programmerProcedure"]
                self.assertEqual(procedure["protectAttemptLimit"], 25)
                self.assertEqual(procedure["unprotectAttemptLimit"], 1000)
                self.assertTrue(procedure["protectAllBeforeUnprotect"])
                self.assertFalse(procedure["inSystemTechniqueAvailable"])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(len(record["remainingFields"]), 1)
        conflicts = self.reviews["M29W040B"]["verification"]["sourceConflicts"]
        self.assertEqual(conflicts[0]["field"], "hardwareSignatureDeviceAddressA0")
        conflicts = self.reviews["M29W010B"]["verification"]["sourceConflicts"]
        self.assertEqual(conflicts[0]["field"], "grade3ElectricalAndTimingScope")

    def test_st_legacy_spi_eeprom(self):
        for model, capacity, bits in (("ST95P02", 256, 8), ("ST95P04", 512, 9), ("ST95P08", 1024, 10)):
            chip, record = self.chips[model], self.reviews[model]
            self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=16))
            self.assertEqual(chip["voltageMv"]["selected"], 0)
            self.assertNotIn("profile", chip)
            self.assertEqual(chip["statusRegisters"]["source"], "Datasheet")
            self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"][0], "WIP")
            self.assertEqual(record["verifiedValues"]["statusFixedHighMask"]["value"], "F0")
            self.assertEqual(record["verifiedValues"]["memoryAddressing"]["value"],
                             dict(addressBytes=1, significantAddressBits=bits, addressBitsInOpcode=bits-8))

    def test_gigadevice_base_and_grouped_revision_facts(self):
        models = ["GD25LQ40", "GD25LQ80", "GD25Q16(B)", "GD25Q20(B)",
                  "GD25Q40(B)", "GD25Q80(B)",
                  "GD25LQ128E/GD25LB128E/GD25LR128E/GD25LQ128D/GD25LQ128C"]
        for model in models:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                conflict = model in ("GD25LQ80", "GD25Q20(B)", "GD25Q40(B)")
                self.assertEqual(record["status"], "fields-reviewed" if conflict else "reviewed")
                if conflict:
                    self.assertTrue(any("CMP/S14" in field for field in record["remainingFields"]))
                self.assertEqual(chip["statusRegisters"]["protocol"], "datasheet-only")
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
                self.assertTrue(all(r["editableMask"] == "00" for r in chip["statusRegisters"]["registers"]))
                self.assertEqual(chip["geometry"]["pageBytes"], 256)
                self.assertNotIn("profile", chip)
        for model in ("GD25LQ40", "GD25LQ80"):
            chip, record = self.chips[model], self.reviews[model]
            self.assertEqual(chip["voltageMv"]["selected"], 1695)
            self.assertEqual(chip["statusRegisters"]["registers"][1]["bits"],
                             ["SRP1", "QE", "SUS2", "LB1", "LB2", "LB3", "CMP", "SUS1"])
            self.assertEqual(record["verifiedValues"]["voltageOperatingRangeMv"]["value"],
                             dict(min=1650, max=1950))
        self.assertTrue(any("CMP/S14" in field for field in self.reviews["GD25LQ80"]["remainingFields"]))
        model = "GD25LQ128E/GD25LB128E/GD25LR128E/GD25LQ128D/GD25LQ128C"
        variants = self.reviews[model]["modelVariantFacts"]
        qe = variants["GD25LB128E"]["facts"]["statusRegisters"]["value"]["registers"][1]
        self.assertEqual(qe["fixedOneMask"], "02")
        self.assertNotIn("fixedOneMask", variants["GD25LQ128E"]["facts"]["statusRegisters"]["value"]["registers"][1])
        for model in ("GD25Q32(B)", "GD25Q64(B)", "GD25B128B/GD25Q128B"):
            record = self.reviews[model]
            self.assertEqual(record["status"], "pending")
            self.assertEqual(len(record["modelVariantFacts"]), 1)
            self.assertFalse(record["reviewedFields"])

    def test_eon_boot_identification_and_mode_sensitive_status_writes(self):
        for density, bottom, top in (("05", "95", "25"), ("10", "30", "40"), ("20", "31", "41"),
                                     ("40", "32", "42"), ("80", "33", "43"), ("16", "34", "44"),
                                     ("32", "35", "45"), ("64", "36", "46")):
            model = "EN25B" + density
            self.assertEqual(self.chips[model]["idMatch"], self.chips[model + "T"]["idMatch"])
            for name, code, boot in ((model, bottom, "bottom"), (model + "T", top, "top")):
                self.assertEqual(self.reviews[name]["protocolFacts"]["legacyId90h"],
                                 dict(dummyBytes=2, addressByte="00", responseHex="1C" + code, boot=boot))
        for model, mask in (("EN25P05", "0C"), ("EN25B16T", "1C")):
            status = self.chips[model]["statusRegisters"]
            self.assertEqual(status["registers"][0]["editableMask"], mask)
            self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])
        for model in ("EN25B32", "EN25F20", "EN25Q64", "EN25QH32B", "EN25QH64A", "EN25Q80A",
                      "EN25Q32(A/B)", "EN25Q80(A)", "EN25QA32", "EN25QA64", "EN25QA128"):
            status = self.chips[model]["statusRegisters"]
            self.assertEqual(status["writeCommands"], [], model)
            self.assertTrue(all(r["editableMask"] == "00" for r in status["registers"]), model)
        self.assertEqual(self.chips["EN25QA32"]["statusRegisters"]["registers"][0]["bits"][5:], ["BP3", "EBL", "PPB"])
        self.assertEqual(self.reviews["EN25QA32"]["status"], "fields-reviewed")
        self.assertEqual(self.reviews["EN25S10"]["protocolFacts"]["blockEraseCommand"], "52")
        self.assertEqual(self.reviews["EN25S20"]["protocolFacts"]["blockEraseCommand"], "D8")

    def test_eon_unsuffixed_models_and_status_variants(self):
        models = ("EN25F05", "EN25F10", "EN25LF10", "EN25LF20", "EN25LF40",
                  "EN25QH64", "EN25QH128", "EN25S10", "EN25S20", "EN25S16", "EN25S32", "EN25S64")
        for model in models:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["protocolFacts"]["enterOtpModeCommand"], "3A")
                self.assertFalse(record["protocolFacts"]["hostStatusWrites"])
                self.assertEqual(chip["statusRegisters"]["protocol"], "datasheet-only")
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
                self.assertEqual(chip["geometry"]["pageBytes"], 256)
                self.assertEqual(chip["voltageMv"]["selected"], 1800 if model.startswith("EN25S") else 0)
                self.assertNotIn("profile", chip)
        for model in ("EN25QH64", "EN25QH128"):
            self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][5:7], ["BP3", "WHDIS"])
        for model in ("EN25S16", "EN25S32", "EN25S64"):
            registers = self.chips[model]["statusRegisters"]["registers"]
            self.assertEqual(registers[0]["bits"][5:7], ["BP3", "WPDIS"])
            self.assertEqual(registers[1]["readCommand"], "09")
            self.assertEqual(registers[1]["bits"], ["", "WEL", "WSE", "WSP", "", "Fail", "", "WIP"])
        self.assertEqual(self.reviews["EN25LF40"]["verifiedValues"]["voltageOperatingRangeMv"]["value"],
                         dict(min=2300, max=3600))
        ambiguous = self.reviews["EN25Q80(A)"]
        self.assertEqual(ambiguous["status"], "pending")
        self.assertEqual(list(ambiguous["modelVariantFacts"]), ["EN25Q80A"])

    def test_eon_lf05_exact_geometry_otp_and_power_up_scope(self):
        chip, record = self.chips["EN25LF05"], self.reviews["EN25LF05"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(chip["idMatch"], [dict(value="1C3110", mask="FFFFFF")])
        self.assertEqual(chip["geometry"], dict(capacityBytes=65536, pageBytes=256))
        self.assertEqual((chip["voltageMv"]["selected"], chip["clockHz"]), (0, 468750))
        self.assertNotIn("profile", chip)
        document = record["documents"][0]
        self.assertEqual((document["version"], document["pageCount"]),
                         ("Revision D, December 18, 2008", 32))
        self.assertTrue(record["verification"]["reviewerModel"])
        facts = record["protocolFacts"]
        self.assertEqual(facts["geometry"]["blockBytes"], 32768)
        self.assertEqual(facts["blockEraseCommands"], ["D8", "52"])
        self.assertEqual(facts["identification"]["jedec"],
                         dict(command="9F", addressBytes=0, dummyBytes=0, responseHex="1C3110"))
        self.assertEqual(facts["identification"]["legacy90"]["responseHex"], "1C05")
        self.assertEqual(facts["identification"]["legacy90Reversed"]["responseHex"], "051C")
        self.assertEqual(facts["otp"]["addressRangeHex"], ["00F000", "00F0FF"])
        self.assertEqual((facts["enterOtpModeCommand"], facts["exitOtpModeCommand"]), ("3A", "04"))
        self.assertEqual(facts["status"]["normalWritableMask"], "9C")
        status = chip["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual(status["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "", "", "SRP"])
        self.assertEqual((status["registers"][0]["readOnlyMask"],
                          status["registers"][0]["editableMask"]), ("FF", "00"))
        self.assertEqual(status["writeCommands"], [])
        self.assertFalse(facts["hostStatusWrites"])
        self.assertEqual(facts["interface"]["pinsByPackage"]["SOP8"],
                         facts["interface"]["pinsByPackage"]["VDFN8"])
        self.assertEqual(facts["timing"]["read03MaxHz"], 33_000_000)
        self.assertEqual(facts["timing"]["fastReadMaxHz"], 75_000_000)
        self.assertEqual(facts["timing"]["maxChipEraseMs"], 2000)
        table = {row["bp"]: row for row in facts["protection"]["tableAsPrinted"]}
        self.assertEqual(table["100"]["protectedBytes"], 0)
        self.assertEqual(table["101"]["protectedBytes"], 57344)
        self.assertEqual(table["110"]["protectedBytes"], 61440)
        self.assertEqual(facts["protection"]["chipEraseAcceptedBpAsProse"], "000")
        self.assertFalse(facts["protection"]["hostProtectionTableConfigured"])
        self.assertEqual(record["verifiedValues"]["voltageOperatingRangeMv"]["value"],
                         dict(min=2350, max=3600))
        self.assertEqual(facts["powerUpAsPrinted"]["tableNoteVccMinMv"], 2700)
        self.assertEqual(len(record["remainingFields"]), 2)
        self.assertIn("powerUpSupplyScope",
                      [conflict["field"] for conflict in record["verification"]["sourceConflicts"]])

    def test_eon_gl064_boot_maps_original_a_and_command_ambiguities(self):
        for boot, suffix in (("B", "00"), ("T", "01")):
            model = f"EN29GL064(A){boot}"
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(chip["geometry"], dict(capacityBytes=8388608, pageBytes=0))
                self.assertEqual(chip["idMatch"], [dict(value="7F1C7E10" + suffix, mask="FFFFFFFFFF")])
                self.assertEqual((chip["clockHz"], chip["voltageMv"]["selected"]), (0, 2700))
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)
                facts = record["protocolFacts"]
                geometry = facts["geometry"]
                sectors = geometry["sectorsAscending"]
                self.assertEqual(len(sectors), 135)
                self.assertEqual([sector["number"] for sector in sectors], list(range(135)))
                self.assertEqual(sum(sector["sizeBytes"] for sector in sectors), 8388608)
                self.assertEqual(len({sector["persistentProtectionGroup"] for sector in sectors}), 42)
                for previous, current in zip(sectors, sectors[1:]):
                    self.assertEqual(int(previous["endHex"], 16) + 1, int(current["startHex"], 16))
                expected = [8192] * 8 + [65536] * 127 if boot == "B" else [65536] * 127 + [8192] * 8
                self.assertEqual([sector["sizeBytes"] for sector in sectors], expected)
                self.assertTrue(geometry["independentOriginalMap"]["sameSectorAndGroupMap"])
                self.assertEqual(facts["identification"]["deviceByteOffsetsHex"], ["002", "01C", "01E"])
                self.assertEqual(facts["identification"]["deviceWordValuesHex"], ["227E", "2210", "22" + suffix])
                commands = facts["commandsAsPrinted"]
                self.assertEqual(commands["lockEntryByteAsPrinted"][1], ["55", "55"])
                self.assertEqual(commands["ppbLockEntryByteAsPrinted"][1], ["555", "55"])
                self.assertEqual(commands["bufferAbortByteAsPrinted"][-1], ["555", "F0"])
                self.assertEqual(commands["wordBufferCountMaxAsLegend"], 31)
                self.assertEqual(geometry["writeBufferMaxWordsAsProse"], 16)
                variants = record["modelVariantFacts"]
                self.assertEqual(set(variants), {f"EN29GL064{boot}", f"EN29GL064A{boot}"})
                self.assertEqual(variants[f"EN29GL064{boot}"]["facts"]["chipEraseMaxMsExcludingPreprogram"], 140000)
                self.assertEqual(variants[f"EN29GL064A{boot}"]["facts"]["chipEraseMaxMsExcludingPreprogram"], 60000)
                self.assertFalse(facts["operationTiming"]["eraseMaxIncludesInternalPreprogram"])
                self.assertFalse(facts["originalErratum"]["appliedToASilicon"])
                self.assertEqual(facts["originalErratum"]["addressToCeSetupMinNs"], 5)
                self.assertFalse(record["verification"]["executorProfileConfigured"])
                self.assertGreaterEqual(len(record["verification"]["sourceConflicts"]), 7)
                self.assertTrue(record["verification"]["reviewerModel"])

    def test_eon_d80_exact_publication_and_readonly_status(self):
        chip, record = self.chips["EN25D80"], self.reviews["EN25D80"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(record["verifiedValues"]["geometry.capacityBytes"]["value"], 1048576)
        self.assertTrue(record["verification"]["exactDatasheetObtained"])
        self.assertEqual(chip["idMatch"], [dict(value="1C3014", mask="FFFFFF")])
        self.assertEqual(chip["geometry"]["pageBytes"], 256)
        self.assertEqual(chip["voltageMv"], dict(selected=3300))
        self.assertEqual(chip["statusRegisters"]["source"], "Datasheet")
        self.assertEqual(chip["statusRegisters"]["protocol"], "datasheet-only")
        self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
        self.assertFalse(record["protocolFacts"]["otp"]["value"]["byteAddressMappingEstablished"])
        self.assertTrue(record["remainingFields"])
        self.assertTrue(record["sourceAttempts"])
        lf05 = self.reviews["EN25LF05"]
        revisions = {document["version"] for document in lf05["documents"]}
        self.assertEqual(revisions, {"Revision D, December 18, 2008", "Revision C, June 23, 2008"})
        self.assertFalse(lf05["verification"]["sourceConflicts"][0]["earlierReference"]["powerUpTableHas2700MvNote"])

    def test_pmc_small_lv_identification_and_protection_by_revision(self):
        groups = (
            ("7B", 65536, ("PM25LV512", "PM25LV512A", "PM25LV512_", "Pm25LV512(A)")),
            ("7C", 131072, ("PM25LV010", "PM25LV010A", "PM25LV010_", "Pm25LV10")),
            ("7D", 262144, ("PM25LV020", "PM25LV020_", "Pm25LV20")),
            ("7E", 524288, ("PM25LV040", "PM25LV040_", "Pm25LV40")),
        )
        for device, size, names in groups:
            signature = dict(command="AB", dummyBytes=3, sequence="9D" + device + "7F")
            jedec = dict(command="9F", sequence="7F9D" + device)
            for model in names:
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    facts, values = record["protocolFacts"], record["verifiedValues"]
                    self.assertEqual(chip["geometry"], dict(capacityBytes=size, pageBytes=256))
                    self.assertEqual(facts["blockBytes"], 32768 if size <= 131072 else 65536)
                    self.assertEqual(facts["sectorBytes"], 4096)
                    common_jedec = device in ("7D", "7E") or model == "PM25LV010A"
                    self.assertEqual(chip["idMatch"], [dict(value=jedec["sequence"], mask="FFFFFF")]
                                     if common_jedec else [])
                    self.assertEqual(values["documentedIdentification"],
                                     [jedec, signature] if common_jedec else [signature])
                    status = chip["statusRegisters"]
                    self.assertEqual([reg["readCommand"] for reg in status["registers"]],
                                     ["05", "A1"] if common_jedec else ["05"])
                    if model in ("PM25LV512", "PM25LV512A", "PM25LV010A", "PM25LV020"):
                        self.assertEqual(record["status"], "reviewed")
                        self.assertEqual(status["registers"][0]["editableMask"], "0C")
                    else:
                        self.assertEqual(record["status"], "fields-reviewed")
                        self.assertEqual(status["writeCommands"], [])
                        self.assertTrue(all(reg["editableMask"] == "00" for reg in status["registers"]))
        variants = self.reviews["PM25LV010"]["modelVariantFacts"]
        early, late = (variants["Pm25LV010-" + rev]["facts"] for rev in ("1.4", "1.2"))
        self.assertEqual([item["command"] for item in early["documentedIdentification"]], ["AB"])
        self.assertEqual(late["documentedIdentification"][0], dict(command="9F", sequence="7F9D7C"))
        self.assertEqual((early["maxNormalReadHz"], late["maxNormalReadHz"]), (20000000, 33000000))
        self.assertEqual((early["statusBitsLowFirst"][7], late["statusBitsLowFirst"][7]), ("WPEN", "SRWD"))
        self.assertNotIn("configurationRegister", early)
        self.assertEqual(late["configurationRegister"]["read"], "A1")
        self.assertIn("03FFFFh", self.reviews["PM25LV040"]["remainingFields"][0])

    def test_pmc_lv080_and_lv016_identification_by_revision(self):
        for number, short, device in (("080", "80", "13"), ("016", "16", "14")):
            part = "Pm25LV" + number
            exact = part.upper() + "B"
            jedec = dict(command="9F", sequence="7F9D" + device)
            signature = dict(command="AB", dummyBytes=3, sequence=device)
            for model in (exact, part.upper() + "_", "Pm25LV" + short):
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    self.assertEqual(chip["idMatch"], [dict(value=jedec["sequence"], mask="FFFFFF")])
                    self.assertEqual(record["status"], "fields-reviewed")
                    facts = record["protocolFacts"]
                    config = facts["configurationRegister"]
                    self.assertEqual((config["subsectorCount"], config["subsectorBytes"]), (4, 1024))
                    self.assertEqual(chip["statusRegisters"]["registers"][1]["editableMask"], "00")
                    ids = record["verifiedValues"]["documentedIdentification"]
                    if model == exact:
                        self.assertEqual(ids, [jedec, signature])
                        self.assertEqual(facts["rdidTable"]["command"], "90")
                        self.assertIn("0000 1011b", facts["rdidTable"]["discrepancy"])
                        self.assertEqual(facts["sectorErase"], ["D7", "20"])
                        self.assertEqual(facts["chipErase"], ["C7", "60"])
                    else:
                        self.assertEqual(ids, [jedec])
                        variants = record["modelVariantFacts"]
                        self.assertEqual(variants[part]["facts"]["documentedIdentification"],
                                         [jedec, dict(command="AB", dummyBytes=3, sequence="9D" + device + "7F")])
                        self.assertEqual(variants[part + "B"]["facts"]["documentedIdentification"], [jedec, signature])
                        self.assertEqual(facts["sectorErase"], ["D7"])
                        self.assertEqual(facts["chipErase"], ["C7"])

    def test_pmc_ld_wd_identification_and_variant_limits(self):
        for model, device, block, mask in (("PM25LD256C", "2F", 32768, "0C"),
                                           ("PM25LD512C", "20", 32768, "0C"),
                                           ("PM25LD010C", "21", 32768, "0C"),
                                           ("PM25LD020C", "22", 65536, "0C"),
                                           ("PM25LD040", "7E", 65536, "1C"),
                                           ("PM25LD040C", "7E", 65536, "1C"),
                                           ("PM25WD020", "32", 65536, "0C"),
                                           ("PM25WD040", "33", 65536, "1C")):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["idMatch"], [dict(value="7F9D" + device, mask="FFFFFF")])
                self.assertEqual(record["protocolFacts"]["blockBytes"], block)
                registers = chip["statusRegisters"]["registers"]
                self.assertEqual([(r["readCommand"], r["editableMask"]) for r in registers], [("05", mask)])
                commands = {item["command"] for item in record["verifiedValues"]["documentedIdentification"]}
                self.assertEqual(commands, {"9F", "AB", "90"} if device == "7E" else {"9F", "AB"})
        for model in ("PM25WD020", "PM25WD040"):
            self.assertEqual(self.chips[model]["voltageMv"]["selected"], 1800)
            self.assertEqual(self.reviews[model]["verifiedValues"]["voltageMv"], dict(min=1650, max=1950))
        for model, identifier in (("Pm25LD040(C)", "7F9D7E"), ("Pm25LD512(C)", "7F9D20")):
            row = self.reviews[model]
            self.assertEqual(row["status"], "fields-reviewed")
            self.assertEqual(set(row["modelVariantFacts"]), {model[:-3], model[:-3] + "C"})
            self.assertEqual(self.chips[model]["idMatch"], [dict(value=identifier, mask="FFFFFF")])
            self.assertEqual(self.chips[model]["voltageMv"]["selected"], 2700)
        self.assertEqual(self.reviews["Pm25LD256"]["status"], "pending")
        self.assertNotIn("verifiedValues", self.reviews["Pm25LD256"])

    def test_pmc_lq_separates_candidate_ids_from_confirmed_registers(self):
        for model, candidate in (("Pm25LQ020", "9D1142"), ("Pm25LQ040", "9D1243"), ("Pm25LQ080", "7F9D44")):
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertNotIn("idMatch", record["reviewedFields"])
                self.assertNotIn("jedecId", record["verifiedValues"])
                self.assertEqual(record["candidateModelFacts"][model + "C"]["facts"]["inferred9F"], candidate)
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["registers"][0]["bits"][5:7], ["BP3", "QE"])
                self.assertEqual(status["writeCommands"], [])
        limits = self.reviews["Pm25LQ080"]["protocolFacts"]["maxTimeUsByHeaderRevision"]
        self.assertEqual((limits["0.4.4"]["pageProgram"], limits["0.5"]["pageProgram"]), (700, 1000))
        self.assertEqual(self.reviews["Pm25LQ016"]["status"], "fields-reviewed")

    def test_puya_dual_io_status_and_configurable_page_size(self):
        for model, capacity, identifier in (("P25D80H", 1048576, "856014"),
                                             ("P25D16H", 2097152, "856015")):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                status = chip["statusRegisters"]
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "15"])
                self.assertEqual(status["registers"][1]["bits"][1], "")
                self.assertEqual(status["registers"][2]["bits"], ["", "", "", "", "", "", "", "DP"])
                self.assertEqual(record["verifiedValues"]["pageSizeByConfiguration"]["value"],
                                 {"DP=0": 256, "DP=1": 512})
                self.assertEqual(record["protocolFacts"]["configuration"]["write"], "31")
                self.assertEqual(record["protocolFacts"]["statusWriteRequiredZeroBits"], [9])
                self.assertEqual(record["documents"][1]["pages"]["jedec"], 42 if model == "P25D80H" else 46)
                self.assertEqual(record["status"], "fields-reviewed")

    def test_puya_suspend_register_and_command_tables(self):
        models = [model for model in self.reviews if model.startswith(("P25Q", "P25D"))
                  and self.reviews[model].get("protocolFacts")]
        self.assertEqual(len(models), 35)
        for model in models:
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertTrue(any("S10 and S15" in field for field in record["remainingFields"]))
                self.assertNotIn("eraseSuspendBit", facts)
                self.assertNotIn("programSuspendBit", facts)
                for document in record["documents"]:
                    self.assertEqual(len(document["pages"]["suspendStatusTable"]), 2)
                    self.assertEqual(len(document["pages"]["suspendSequence"]), 2)
                suspend = facts["suspendStatus"]
                self.assertEqual(suspend["statusTable"], {"S10": "SUS2", "S15": "SUS1"})
                self.assertEqual(suspend["suspendSequence"], {"S10": "SUS1", "S15": "SUS2"})
                sr2 = self.chips[model]["statusRegisters"]["registers"][1]
                self.assertEqual(int(sr2["readOnlyMask"], 16) & 0x84, 0x84)
        flash = self.reviews["P25D80H"]
        self.assertEqual(flash["protocolFacts"]["sfdpReadSupport"], {"1-1-4": False, "1-4-4": False})
        self.assertEqual([d["pages"]["sfdpReadSupport"] for d in flash["documents"]], [52, 48])

    def test_puya_high_density_register_commands_and_protection(self):
        for model, density, fast_mhz, read_cr in (
                ("P25Q32H", 32, 104, None), ("P25Q64H", 64, 96, None),
                ("P25Q128H", 128, 120, "15"), ("P25Q32U", 32, 85, "45"),
                ("P25Q64U", 64, 70, None), ("P25Q32L", 32, 85, None),
                ("P25Q64L", 64, 70, "15"), ("P25Q128L", 128, 85, "15")):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                config = facts["configuration"]
                status = chip["statusRegisters"]
                size = density * 131072
                self.assertEqual(chip["geometry"], dict(capacityBytes=size, pageBytes=256))
                self.assertEqual(chip["idMatch"][0]["value"], {32: "856016", 64: "856017", 128: "856018"}[density])
                self.assertEqual(facts["fastReadHz"], fast_mhz * 1000000)
                self.assertEqual(facts["maxTimeMs"]["chipErase"], 800 if density == 128 else 20)
                self.assertEqual(facts["protection"]["bytesByBp2To0WhenBp4Zero"],
                                 [0] + [size >> shift for shift in range(6, -1, -1)])
                self.assertEqual(facts["protection"]["bytesByBp2To0WhenBp4One"],
                                 [0, 4096, 8192, 16384, 32768, 32768, 32768, size])
                self.assertEqual(config.get("read"), read_cr)
                self.assertEqual([r["readCommand"] for r in status["registers"]],
                                 ["05", "35", "15"] if read_cr == "15" else ["05", "35"])
                if model == "P25Q32U":
                    self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
                    self.assertEqual(config["qpiStatusBitRead"], "15")
                else:
                    self.assertEqual(status["writeCommands"], [])
                    self.assertEqual(status["protocol"], "datasheet-only")
                    self.assertNotIn("statusWriteCommands", record["verifiedValues"])
                    self.assertTrue(all(reg["editableMask"] == "00" for reg in status["registers"]))
                if model in ("P25Q32H", "P25Q64H", "P25Q32L"):
                    self.assertEqual(config["readByOrderOption"], {"default": "15", "D": "45"})
                elif model == "P25Q64U":
                    self.assertEqual((config["readByCommandTable"], config["readByFigure"]), ("15", "45"))
                if density == 128:
                    self.assertEqual(config["pageBytesByMpm1Mpm0"],
                                     {"00": 256, "01": 512, "10": 1024, "11": "reserved"})
                else:
                    self.assertEqual(config["pageBytesByQP"], {"0": 256, "1": 1024})

    def test_py25q64ha_config_and_status_write_lengths(self):
        chip, record = self.chips["PY25Q64HA"], self.reviews["PY25Q64HA"]
        self.assertEqual(record["status"], "reviewed")
        self.assertEqual(chip["idMatch"], [dict(value="852017", mask="FFFFFF")])
        status = chip["statusRegisters"]
        self.assertEqual(status["registers"][1]["bits"][2], "EP_FAIL")
        self.assertEqual(status["registers"][2]["bits"], ["DLP", "DC", "WPS", "", "", "DRV0", "DRV1", "HOLD/RST"])
        self.assertEqual(status["registers"][2]["editableMask"], "00")
        facts = record["protocolFacts"]
        self.assertEqual(facts["configuration"]["defaultDriveByOrderOption"], {"H": "00", "Y": "01"})
        self.assertTrue(facts["oneByte01PreservesHighByte"])
        self.assertEqual(facts["statusWriteDataBytesByOpcode"], {"01": [1, 2], "31": [1]})
        self.assertEqual(facts["maxTimeMs"], dict(writeStatus=12, writeConfiguration=12, pageProgram=2.4,
                                                  sectorErase=150, blockErase32K=600, blockErase64K=1000, chipErase=40000))

    def test_puya_q80_and_q16_configurable_page_and_status_frames(self):
        for density, capacity, identifier in (("80", 1048576, "856014"), ("16", 2097152, "856015")):
            for suffix, supply, read_mhz in (("H", (2300, 3600), 55), ("U", (1650, 3600), 33),
                                              ("L", (1650, 2000), 33)):
                model = f"P25Q{density}{suffix}"
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertEqual(len(record["remainingFields"]), 1)
                    self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                    self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                    self.assertEqual(record["verifiedValues"]["voltageMv"], dict(min=supply[0], max=supply[1]))
                    status = chip["statusRegisters"]
                    self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
                    self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "15"])
                    self.assertEqual([r["editableMask"] for r in status["registers"]], ["7C", "40", "00"])
                    self.assertEqual(status["registers"][2]["bits"], [""] * 7 + ["DP"])
                    facts = record["protocolFacts"]
                    self.assertEqual(facts["configuration"]["write"], "31")
                    self.assertEqual(facts["programWrapAndEraseBytesByDP"], {"0": 256, "1": 512})
                    self.assertEqual(facts["oneByteWriteClears"], ["CMP", "QE", "SRP1"])
                    self.assertEqual(facts["read03Hz"], read_mhz * 1000000)
                    self.assertEqual(facts["maxTimeMs"]["chipErase"], 20)
                    self.assertEqual(facts["protection"]["bytesByBp2To0WhenBp4One"][6], capacity)

    def test_puya_h_u_l_and_p25d_low_density_manual_identity(self):
        shared = ("856010", "856011", "856012", "856013")
        for models, ids, selected_mv, supply in (
                (("P25Q05H", "P25Q10H", "P25Q20H", "P25Q40H"), shared, 0, (2300, 3600)),
                (("P25Q05U", "P25Q10U", "P25Q20U", "P25Q40U"), shared, 0, (1650, 3600)),
                (("P25Q05L", "P25Q10L", "P25Q20L", "P25Q40L"), shared, 1800, (1650, 2000)),
                (("P25D05H", "P25D10H", "P25D20H", "P25D40H"), shared, 0, (2300, 3600)),
                (("P25Q06H", "P25Q11H", "P25Q21H"), ("854010", "854011", "854012"), 0, (2300, 3600))):
            for index, model in enumerate(models):
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertEqual(len(record["remainingFields"]), 1)
                    self.assertEqual(chip["geometry"], dict(capacityBytes=65536 << index, pageBytes=256))
                    self.assertEqual(chip["idMatch"], [dict(value=ids[index], mask="FFFFFF")])
                    self.assertEqual(record["verifiedValues"]["jedecId"], ids[index])
                    self.assertEqual(chip["voltageMv"]["selected"], selected_mv)
                    self.assertEqual(chip["clockHz"], 468750)
                    self.assertEqual(record["verifiedValues"]["voltageMv"],
                                     dict(min=supply[0], max=supply[1]))
                    facts = record["protocolFacts"]
                    legacy = ("09", "10", "11", "12")[index]
                    self.assertEqual((facts["readId"], facts["electronicIdAB"], facts["manufacturerDeviceId90"]),
                                     ("9F", legacy, "85" + legacy))
                    self.assertEqual(facts["maxTimeMs"]["writeStatus"], 12)
                    self.assertEqual(facts["pageWrapBytes"], 256)
                    status = chip["statusRegisters"]
                    registers = status["registers"]
                    config = model in ("P25Q06H", "P25Q11H", "P25Q21H")
                    self.assertEqual([reg["readCommand"] for reg in registers],
                                     ["05", "35", "15"] if config else ["05", "35"])
                    if model.startswith("P25D"):
                        self.assertEqual(facts["ioWidths"], [1, 2])
                        self.assertEqual(facts["statusWriteRequiredZeroBits"], [9])
                        self.assertEqual(facts["oneByteWriteClears"], ["CMP", "SRP1"])
                        self.assertEqual(registers[1]["bits"][1], "")
                        self.assertEqual(status["protocol"], "datasheet-only")
                        self.assertEqual(status["writeCommands"], [])
                        self.assertEqual([reg["editableMask"] for reg in registers], ["00", "00"])
                        continue
                    self.assertEqual((status["source"], status["model"], status["protocol"]),
                                     ("Datasheet", model, "catalog-status-v1"))
                    self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
                    self.assertEqual([reg["editableMask"] for reg in registers[:2]], ["7C", "40"])
                    self.assertEqual(registers[1]["bits"][1], "QE")
                    if config:
                        self.assertEqual(registers[2]["bits"][5:7], ["DRV0", "DRV1"])
                        self.assertEqual(registers[2]["editableMask"], "00")

    def test_everspin_mram_classification_and_byte_writes(self):
        for model, capacity in (("MR25H256", 32768), ("MR25H10", 131072), ("MR25H40", 524288)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["bus"], "SPI_MRAM")
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=1))
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertEqual(chip["clockHz"], 0)
                self.assertEqual(chip["idMatch"], [])
                self.assertNotIn("profile", chip)
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["protocolFacts"]["addressBytes"], 2 if capacity == 32768 else 3)
                facts = record["verifiedValues"]["writeBehavior"]["value"]
                self.assertEqual(facts["minimumIndependentWriteUnitBytes"], 1)
                self.assertIsNone(facts["physicalPageBytes"])
                self.assertTrue(facts["wholeArrayWritableInSingleCommand"])
                self.assertEqual(facts["rolloverBoundaryBytes"], capacity)
        status = self.reviews["MR25H40"]["verifiedValues"]["statusRegister"]["value"]
        self.assertIn("readAfterReadRestriction", status)
        self.assertEqual(self.reviews["MR25H40"]["protocolFacts"]["statusReadsAfterRead"], 2)
        record = self.reviews["MR25H128"]
        self.assertEqual(record["status"], "pending")
        self.assertFalse(record["reviewedFields"])
        self.assertEqual(list(record["candidateModelFacts"]), ["MR25H128A"])

    def test_serial_memory_geometry_voltage_and_identification(self):
        for model in ("IS25C32", "IS25C64", "HN58X2508", "HN58X2516", "R1EX25008A", "R1EX25016A"):
            self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 32)
        self.assertEqual(self.chips["AT45D041"]["voltageMv"]["selected"], 5000)
        for model, ident in (("GD25Q128", "C84018"), ("GD25VE20C", "C84212"), ("SST29EE020A", "BF0024")):
            self.assertEqual(self.chips[model]["idMatch"], [{"value": ident, "mask": "FFFFFF"}])
        status = self.chips["GD25Q128"]["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertFalse(status["writeCommands"])

    def test_serial_eeprom_registers_and_voltage_dependent_limits(self):
        for model, flag, low_voltage_ms in (("IS25C32", "WPEN", 20), ("IS25C64", "WPEN", 20),
                                            ("IS25C32A", "WPEN", 10), ("HN58X2508", "SRWD", 8),
                                            ("R1EX25008A", "SRWD", 8), ("R1EX25064A", "SRWD", 5)):
            with self.subTest(model=model):
                register, = self.chips[model]["statusRegisters"]["registers"]
                self.assertEqual(register["bits"][7], flag)
                limits = self.reviews[model]["protocolFacts"]["acLimitsByVoltage"]
                self.assertEqual(limits[0]["minSupplyMv"], 1800)
                self.assertEqual(limits[0]["maxWriteCycleMs"], low_voltage_ms)
        for model in ("HN58X2502", "HN58X2504", "R1EX25002A", "R1EX25004A"):
            self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 16)
            self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][4:], [""] * 4)
        for model in ("HN58X2502", "HN58X2504"):
            self.assertEqual(self.reviews[model]["status"], "fields-reviewed")
        for model in ("R1EX25002A", "R1EX25004A"):
            self.assertEqual(self.reviews[model]["status"], "reviewed")
            self.assertEqual(self.reviews[model]["protocolFacts"]["status"]["fixedReadValue"], "F0")
        for prefix in ("S-25A", "S-25C"):
            for density in ("010", "020", "040"):
                model = prefix + density + "A"
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 8)
                self.assertEqual(self.reviews[model]["protocolFacts"]["physicalPageBytes"], 16)

    def test_adesto_ff_xe_visible_id_and_direct_registers(self):
        for family, suffix, variant in (("FF", "A", "08"), ("XE", "D", "0C")):
            for size, density in ((4, "44"), (8, "45"), (16, "46"), (32, "47")):
                model = f"AT25{family}{size:02}1{suffix}"
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    ident = f"1F{density}{variant}"
                    values = record["verifiedValues"]
                    self.assertEqual(values["idMatch.value"], ident)
                    self.assertEqual(chip["idMatch"], [dict(value=ident, mask="FFFFFF")])
                    self.assertEqual(record["protocolFacts"]["readId"]["initialVariantResponseHex"], ident + "0100")
                    status = chip["statusRegisters"]
                    self.assertEqual(values["statusRegisters.layout"], status)
                    regs = status["registers"]
                    self.assertEqual([reg["readCommand"] for reg in regs], ["05", "35", "15"])
                    self.assertEqual([cmd["command"] for cmd in status["writeCommands"]], ["01", "31", "11"])
                    self.assertEqual(regs[0]["bits"][5:7], ["TB", "BPSIZE"])
                    self.assertEqual(regs[1]["bits"][3:6], ["SL1", "SL2", "SL3"])
                    self.assertEqual(int(regs[1]["readOnlyMask"], 16) & 0x38, 0x38)
                    self.assertEqual([reg["editableMask"] for reg in regs],
                                     ["0C", "00", "00"] if model == "AT25FF161A" else ["1C", "40", "00"])
                    self.assertEqual(values["eraseBytesByCommand"].get("DB"), 256 if family == "XE" else None)

    def test_at45db322f_same_id_distinct_page_modes(self):
        for size, bit in ((256, 1), (264, 0)):
            model = f"AT45DB322F_page{size}"
            chip, record = self.chips[model], self.reviews[model]
            self.assertEqual(chip["idMatch"], [dict(value="1F2702", mask="FFFFFF")])
            self.assertEqual(chip["geometry"], dict(capacityBytes=16384 * size, pageBytes=size))
            self.assertNotIn("statusRegisters", chip)
            facts = record["protocolFacts"]
            self.assertEqual(facts["statusRead"]["command"], "D7")
            self.assertEqual(facts["statusRead"]["readLength"], 2)
            modes = facts["pageModes"]
            self.assertEqual(modes["catalogMode"], size)
            mode = "binary" if size == 256 else "native"
            self.assertEqual(modes["pageSizeBit"][mode], bit)
            self.assertEqual(modes["configure" + mode.title() + "Hex"], "3D2A80A6" if bit else "3D2A80A7")

    def test_rohm_spi_page_address_and_protection_by_density(self):
        for families, density, bits, page in (
            ("HL", "010", 7, 16), ("HL", "020", 8, 16), ("HL", "040", 9, 16),
            ("HL", "080", 10, 32), ("HL", "160", 11, 32), ("HLS", "320", 12, 32),
            ("LS", "640", 13, 32), ("S", "128", 14, 64), ("S", "256", 15, 64),
            ("G", "512", 16, 128), ("G", "1M", 17, 256),
        ):
            for family in families:
                model = "BR25" + family + density
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    self.assertEqual(record["status"], "reviewed")
                    self.assertEqual(chip["geometry"], dict(capacityBytes=1 << bits, pageBytes=page))
                    self.assertNotIn("profile", chip)
                    values = record["verifiedValues"]
                    self.assertEqual(set(values["physicalPageBytesByModel"].values()), {page})
                    addr = values["memoryAddressing"]
                    self.assertEqual(addr["significantAddressBits"], bits)
                    self.assertEqual(addr["addressBytes"], 1 if bits <= 9 else 2 if bits <= 16 else 3)
                    self.assertEqual(addr.get("opcodeBitForA8"), 3 if bits == 9 else None)
                    if bits == 9:
                        self.assertEqual((addr["readWhenA8Set"], addr["writeWhenA8Set"]), ("0B", "0A"))
                    self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"],
                                     ["R/B", "WEN", "BP0", "BP1", "", "", "", "" if bits <= 9 else "WPEN"])
                    self.assertEqual(record["protocolFacts"]["statusFixedOneMask"], "F0" if bits <= 9 else "00")

    def test_rohm_ordering_options_and_short_form_limits(self):
        options = self.reviews["BR25H010"]["verifiedValues"]["limitsByOrderingOption"]
        self.assertEqual({k: (v["clockStepsMvHz"][-1][1], v["maxWriteCycleMs"]) for k, v in options.items()},
                         {"BR25H010-W": (5000000, 5), "BR25H010-2C": (10000000, 4),
                          "BR25H010xxx-5AC": (20000000, 3.5)})
        self.assertNotIn("lockableIdPage", options["BR25H010-2C"])
        self.assertEqual(options["BR25H010xxx-5AC"]["lockableIdPage"]["factoryPrefixHex"], "2F0007")
        options = self.reviews["BR25S128"]["verifiedValues"]["limitsByOrderingOption"]
        self.assertEqual(options["BR25S128-W"]["clockStepsMvHz"][-1], [4500, 20000000])
        self.assertEqual(options["BR25S128GUZ-W"]["clockStepsMvHz"][-1], [2500, 10000000])
        for model in ("BR25010", "BR25320", "BR95010", "BR95160"):
            record = self.reviews[model]
            self.assertEqual(record["status"], "fields-reviewed")
            self.assertNotIn("geometry.pageBytes", record["reviewedFields"])
            limits = record["verifiedValues"]
            if model.startswith("BR95"):
                self.assertEqual(limits["maxWriteCycleMs"], 10)
            else:
                self.assertEqual([v["maxWriteCycleMs"] for v in limits["maxWriteCycleMsBySupply"]], [20, 10, 5])
        record = self.reviews["BR24L01"]
        self.assertEqual(record["status"], "pending")
        self.assertFalse(record["reviewedFields"])
        self.assertEqual(list(record["candidateModelFacts"]), ["BR24L01A-W"])
        self.assertTrue(record["documents"])

    def test_boya_q_32_mbit_revisions_and_write_lengths(self):
        for suffix, lengths in (("BS", [8]), ("CS", [8, 16])):
            model = "BY25Q32" + suffix
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts, sr = review["protocolFacts"], chip["statusRegisters"]
                self.assertEqual(review["status"], "reviewed")
                self.assertEqual(chip["idMatch"], [dict(value="684016", mask="FFFFFF")])
                self.assertEqual(facts["statusWrite01DataBits"], lengths)
                self.assertEqual(sr["writeCommands"], [dict(command="01", registers=[0]),
                                                       dict(command="31", registers=[1])])
                self.assertEqual([reg["editableMask"] for reg in sr["registers"]], ["7C", "40", "00"])
                self.assertEqual((sr["registers"][1]["oneTimeMask"], sr["registers"][1]["readOnlyMask"]),
                                 ("38", "87"))
                self.assertEqual(facts["protection"]["cmp0KiBByBP2to0"], [
                    [0, 64, 128, 256, 512, 1024, 2048, 4096], [0, 4, 8, 16, 32, 32, 32, 4096]])
                self.assertEqual(facts["maxMsThrough85C"]["chipErase"], 30000)
                self.assertEqual(facts["maxMsThrough105C"]["chipErase"], 35000)
                self.assertNotIn("profile", chip)

    def test_boya_q_dp_and_conflicting_register_or_protection_tables(self):
        for suffix in ("80BS", "16BS", "64AS", "128AS", "40AW", "80AW", "16AW", "20AL",
                       "80AL", "16AL", "64AL", "256FS"):
            model = "BY25Q" + suffix
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                sr, facts = chip["statusRegisters"], review["protocolFacts"]
                self.assertEqual(review["status"], "fields-reviewed")
                self.assertTrue(review["remainingFields"])
                self.assertEqual(sr["writeCommands"], [])
                self.assertTrue(all(r["editableMask"] == "00" for r in sr["registers"]))
                self.assertEqual((sr["registers"][1]["oneTimeMask"], sr["registers"][1]["readOnlyMask"]),
                                 ("38", "C7"))
                self.assertNotIn("profile", chip)
                if suffix in ("80AW", "80AL"):
                    self.assertEqual(chip["geometry"]["pageBytes"], 256)
                    self.assertEqual(sr["registers"][2]["bits"][7], "DP")
                    self.assertEqual(facts["pageConfiguration"]["pageBytesByDP"], {"0": 256, "1": 512})
                    self.assertEqual([(a["condition"], a["physicalPageBoundaryBytes"])
                                      for a in review["verifiedValues"]["programAlgorithms"]],
                                     [("DP=0", 256), ("DP=1", 512)])
                    self.assertEqual(facts["maxMsThrough85C"]["chipErase"], 12)
                if suffix in ("40AW", "20AL"):
                    self.assertEqual(facts["singleByte01Clears"], ["CMP", "QE", "SRP1"])
                if suffix == "256FS":
                    self.assertEqual((facts["jedecId"], facts["qpiJedecId"]), ("684919", "684819"))
                    self.assertEqual(facts["addressing"]["erase4ByteBytes"],
                                     {"21": 4096, "5C": 32768, "DC": 65536})
                    self.assertEqual(sr["registers"][2]["oneTimeMask"], "04")
                    self.assertEqual(facts["host"]["statusDefaultClockHz"], 468750)

    def test_boya_q_wps_is_not_a_fixed_protection_map(self):
        for model, uid, erase_ms in (("BY25Q32AL", 64, 30000), ("BY25Q128BL", 128, 120000)):
            with self.subTest(model=model):
                chip, review = self.chips[model], self.reviews[model]
                facts = review["protocolFacts"]
                self.assertEqual(review["status"], "reviewed")
                self.assertEqual(facts["uniqueId"]["bits"], uid)
                self.assertEqual(facts["maxMs"]["chipErase"], erase_ms)
                self.assertEqual(facts["protection"]["mapRequiresWPS"], 0)
                self.assertEqual(facts["protection"]["individualLockWPS"], 1)
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [])

    def test_boya_d_as_bp2_and_erase_limits_by_density(self):
        for density, ident, lower_kib, erase_ms in (
            ("10", "684011", [0, 120, 112, 96, 64, 128, 128, 128], 2000),
            ("20", "684012", [0, 248, 240, 224, 192, 128, 256, 256], 5000),
            ("40", "684013", [0, 504, 496, 480, 448, 384, 256, 512], 7500),
            ("80", "684014", [0, 1016, 1008, 992, 960, 896, 768, 1024], 30000),
            ("16", "684015", [0, 2040, 2032, 2016, 1984, 1920, 1792, 2048], 35000),
        ):
            model = "BY25D" + density + "AS"
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts, sr = record["protocolFacts"], chip["statusRegisters"]
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(chip["idMatch"], [dict(value=ident, mask="FFFFFF")])
                self.assertEqual(facts["protection"]["protectedLowerKiBByBP"], lower_kib)
                self.assertEqual(facts["maxChipEraseMs"], erase_ms)
                self.assertEqual(facts["maxBlock64EraseMs"], 3000 if density in ("80", "16") else 1000)
                self.assertEqual(sr["registers"][0]["editableMask"], "1C")
                self.assertEqual(sr["writeCommands"], [dict(command="01", registers=[0])])
                self.assertNotIn("profile", chip)
        self.assertEqual(self.reviews["BY25D16AS"]["protocolFacts"]["read03AcHzAt105C"], 45000000)

    def test_boya_d_protection_and_distinct_revisions_sharing_684013(self):
        for model in ("BY25D40", "BY25D40AS", "BY25D40CS"):
            self.assertEqual(self.chips[model]["idMatch"][0]["value"], "684013")
        for model in ("BY25D05AS", "BY25D40CS"):
            sr = self.chips[model]["statusRegisters"]
            self.assertEqual(self.reviews[model]["status"], "fields-reviewed")
            self.assertEqual(sr["writeCommands"], [])
            self.assertEqual(sr["registers"][0]["readOnlyMask"], "FF")
        cs = self.reviews["BY25D40CS"]["protocolFacts"]
        self.assertEqual(cs["protection"]["sectorsByBit"]["BP4"], [0, 121])
        self.assertEqual(cs["fastPageProgram"], "F2")
        self.assertIn("F2h", self.reviews["BY25D40"]["remainingFields"][0])
        for model in ("BY25D40", "BY25D40AS"):
            self.assertNotIn("fastPageProgram", self.reviews[model]["protocolFacts"])

    def test_zbit_lq_never_issues_an_isolated_sr1_write(self):
        for suffix, ident, write_ms, page_ms, chip_ms in (("80", "5E5014", 15, 1, 15000),
                                                          ("16", "5E5015", 20, 3, 50000),
                                                          ("32", "5E5016", 20, 3, 50000)):
            model = "ZB25LQ" + suffix
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(chip["idMatch"], [dict(value=ident, mask="FFFFFF")])
                self.assertEqual(chip["voltageMv"]["selected"], 1800)
                self.assertEqual((facts["maxStatusWriteMs"], facts["maxPageProgramMs"], facts["maxChipEraseMs"]),
                                 (write_ms, page_ms, chip_ms))
                self.assertIn(37, record["documents"][0]["pages"]["statusRegisters"])
                self.assertIn("CMP, QE and SRP1 change", record["verifiedValues"]["statusRegisters.singleByteWriteEffect"])
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [dict(command="01", registers=[0, 1])])
                self.assertEqual([reg["editableMask"] for reg in chip["statusRegisters"]["registers"]],
                                 ["1C", "40", "00"])
                self.assertTrue(facts["protection"]["cmp1MatchesComplement"])
                self.assertNotIn("profile", chip)

    def test_zbit_unresolved_protection_tables_and_sr3_permissions(self):
        for suffix in ("D40", "D80", "VQ20", "VQ40", "VQ80", "VQ16", "VQ32", "VQ64", "VQ128"):
            model = "ZB25" + suffix
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                sr, facts = chip["statusRegisters"], record["protocolFacts"]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(sr["writeCommands"], facts["host"]["statusWriteCommands"])
                self.assertNotIn("11", [write["command"] for write in sr["writeCommands"]])
                if suffix not in ("VQ80", "VQ16", "VQ32"):
                    self.assertEqual(sr["writeCommands"], [])
                    self.assertTrue(all(reg["readOnlyMask"] == "FF" for reg in sr["registers"]))
                if suffix.startswith("D"):
                    self.assertNotIn("maxBlock32EraseMs", facts)
                else:
                    self.assertEqual(facts["protection"]["cmp1MatchesComplement"], suffix in ("VQ80", "VQ16", "VQ32"))
        self.assertIsNone(self.reviews["ZB25VQ20"]["protocolFacts"]["protection"]["cmp0KiBByBP"]["SEC0"][4])
        self.assertIsNone(self.reviews["ZB25VQ128"]["protocolFacts"]["protection"]["cmp0KiBByBP"]["SEC1"][6])

    def test_intel_s33_bottom_boot_erase_protection_and_ordering(self):
        for code, ident, bulk_ms, protected in (
            ("016", "898911", 128000, [0, 1, 2, 4, 8, 16, 32, 32]),
            ("160", "898911", 128000, [0, 1, 2, 4, 8, 16, 32, 32]),
            ("320", "898912", 256000, [0, 1, 2, 4, 8, 16, 32, 64]),
            ("640", "898913", 512000, [0, 2, 4, 8, 16, 32, 64, 128]),
        ):
            names = [f"QB25F{code}S33B"]
            if code != "640":
                names.append(f"QH25F{code}S33B")
            if code != "016":
                names.append(f"25F{code}S33B8")
            for model in names:
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    facts = record["protocolFacts"]
                    self.assertEqual(chip["idMatch"], [dict(value=ident, mask="FFFFFF")])
                    self.assertEqual(facts["upperSectorsByBP"], protected)
                    self.assertEqual(facts["maxChipEraseMs"], bulk_ms)
                    self.assertEqual((facts["parameterBlockErase"], facts["parameterBlockBytes"],
                                      facts["parameterBlockCount"]), ("40", 8192, 8))
                    self.assertEqual((facts["sectorErase"], facts["sectorBytes"]), ("D8", 65536))
                    self.assertEqual((facts["statusPowerUp"], facts["statusVolatileMask"],
                                      facts["clearFailFlags"]), ("1C", "FF", "30"))
                    self.assertFalse(facts["clearRequiresWriteEnable"])
                    self.assertNotIn("profile", chip)
                    ambiguous = model == "QH25F160S33B"
                    self.assertEqual(record["status"], "fields-reviewed" if ambiguous else "reviewed")
                    self.assertEqual(bool(facts["orderCodes"]), not ambiguous)
                    if model.startswith("Q"):
                        sr = chip["statusRegisters"]
                        self.assertEqual(sr["registers"][0]["editableMask"], "00" if ambiguous else "1C")
                        self.assertEqual(bool(sr["writeCommands"]), not ambiguous)

    def test_nexflash_identification_and_program_granularity(self):
        for suffix, legacy, dev, bulk_ms in (("10", "9D7F7C", "10", 6000), ("20", "9D7F7D", "11", 6000),
                                            ("40", "9D7F7E", "12", 10000), ("80", None, "13", 20000),
                                            ("16", None, "14", 40000), ("32", None, "15", 80000)):
            model = "NX25P" + suffix
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(facts["manufacturerDeviceId90"], "EF" + dev)
                self.assertEqual(facts["deviceIdAB"], dev)
                self.assertEqual(facts["maxChipEraseMs"], bulk_ms)
                self.assertEqual(facts["sectorCount"] * 65536, chip["geometry"]["capacityBytes"])
                self.assertNotIn("profile", chip)
                self.assertGreaterEqual(facts["host"]["statusWriteTimeoutMs"], facts["maxStatusWriteMs"])
                if legacy:
                    self.assertIn("NXSF040I-0405", record["documents"][0]["version"])
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertEqual(chip["idMatch"], [])
                    self.assertEqual(record["unverifiedLegacyIdMatch"], [dict(value=legacy, mask="FFFFFF")])
                    self.assertNotIn("readId", facts)
                    self.assertEqual(facts["eraseD8LowZeroBits"], 16)
                    self.assertEqual(facts["programUnitBytes"], 1)
                else:
                    self.assertEqual(record["status"], "reviewed")
                    self.assertEqual((facts["programUnitBytes"], facts["programAlignmentBytes"]), (2, 2))
                    param = facts["parameterPage"]
                    self.assertEqual((param["program"], param["erase"], param["sizeBytes"]), ("52", "D5", 256))
                    self.assertEqual(facts["upperSectorsByBP"].index(facts["sectorCount"]), param["protectedFromBP"])

    def test_intel_serial_status_and_parallel_member_facts(self):
        for density, identifier in ((160, "898911"), (320, "898912"), (640, "898913")):
            model = f"25F{density}S33B8"
            chip, record = self.chips[model], self.reviews[model]
            self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
            status = chip["statusRegisters"]
            self.assertEqual(status["protocol"], "datasheet-only")
            self.assertEqual(status["writeCommands"], [])
            self.assertEqual(status["registers"][0]["bits"],
                             ["WIP", "WEL", "BP0", "BP1", "BP2", "E_FAIL", "P_FAIL", "SRWD"])
            self.assertTrue(record["verifiedValues"]["statusRegisters"]["value"]["registers"][0]["allBitsVolatile"])
            self.assertEqual(self.reviews[f"25F{density}S33T8"]["status"], "pending")
        for model in ("28F002BC/BL/BV/BX-T", "28F004B5/BE/BV/BX-B", "28F004B5/BE/BV/BX-T",
                      "28F400BV/BX/CE/CV-B", "28F400BV/BX/CE/CV-T"):
            chip, record = self.chips[model], self.reviews[model]
            self.assertEqual(record["status"], "fields-reviewed")
            self.assertEqual(len(record["modelVariantFacts"]), 4)
            self.assertNotIn("idMatch", record["reviewedFields"])
            self.assertNotIn("profile", chip)
            self.assertEqual(chip["geometry"]["pageBytes"], 0 if "28F400" in model else 1)
            for variant in record["modelVariantFacts"].values():
                self.assertIsNone(variant["facts"]["parallelId"]["value"]["spiResponse"])
        facts = self.reviews["28F400BV/BX/CE/CV-B"]["modelVariantFacts"]
        self.assertEqual(facts["28F400CE-B"]["facts"]["voltage.vccRangesMv"]["value"],
                         [dict(min=2700, max=3600), dict(min=4500, max=5500)])
        self.assertEqual(facts["28F400CV-B"]["facts"]["voltage.vccRangesMv"]["value"],
                         [dict(min=3000, max=3600), dict(min=4500, max=5500)])

    def test_giantec_spi_eeprom_pages_and_status_names(self):
        for model, capacity, page, bits in (
            ("GT25C01", 128, 8, 7), ("GT25C02", 256, 16, 8), ("GT25C04", 512, 16, 9),
            ("GT25C08", 1024, 32, 10), ("GT25C16", 2048, 32, 11),
            ("GT25C32", 4096, 32, 12), ("GT25C32A", 4096, 32, 12),
            ("GT25C64", 8192, 32, 13), ("GT25C128", 16384, 64, 14),
            ("GT25C128A", 16384, 64, 14), ("GT25C256", 32768, 64, 15),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=page))
                self.assertEqual(chip["statusRegisters"]["source"], "Datasheet")
                self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"],
                                 ["/RDY", "WEN", "BP0", "BP1", "", "", "",
                                  "" if bits <= 9 else "WPEN"])
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertNotIn("profile", chip)
                self.assertEqual(record["status"], "fields-reviewed" if model == "GT25C01" else "reviewed")
                self.assertEqual(record["verifiedValues"]["memoryAddressing"]["value"],
                                 dict(addressBytes=1 if bits <= 9 else 2,
                                      significantAddressBits=bits, addressBitsInOpcode=1 if bits == 9 else 0))
        for model, clock in (("GT25C128", 2_000_000), ("GT25C128A", 5_000_000)):
            self.assertEqual(self.reviews[model]["protocolFacts"]["acLimitsByVoltage"][0]["maxClockHz"], clock)
        record = self.reviews["GT25C01"]
        addressable = record["verifiedValues"]["addressableBytes"]
        self.assertEqual(addressable["value"], 128)
        self.assertEqual({item["document"] for item in addressable["evidence"]}, {"a0", "d3", "an001"})
        self.assertNotIn("geometry.capacityBytes", record["reviewedFields"])
        self.assertNotIn("geometry.capacityBytes", record["verifiedValues"])
        self.assertIn("geometry.capacityBytes", record["remainingFields"])

    def test_ace93c46_organization_and_program_unit(self):
        for bits, words, address_bits in ((8, 128, 7), (16, 64, 6)):
            chip, record = self.chips[f"ACE93C46@{bits}"], self.reviews[f"ACE93C46@{bits}"]
            self.assertEqual(chip["geometry"], dict(capacityBytes=128, pageBytes=bits // 8))
            self.assertEqual(chip["voltageMv"]["selected"], 5000)
            self.assertNotIn("profile", chip)
            self.assertEqual(record["status"], "reviewed")
            limits = record["verifiedValues"]["acLimitsByDocument"][0]["limits"]
            self.assertEqual([(x["maxClockHz"], x["maxWordWriteMs"]) for x in limits],
                             [(250000, 5), (1000000, 5), (2000000, 5)])
            self.assertEqual(record["verifiedValues"]["memoryOrganization"]["value"],
                             dict(wordBits=bits, wordCount=words, addressBits=address_bits))
            self.assertEqual(record["verifiedValues"]["readFraming"]["value"]["dummyReadBits"], 1)
            self.assertEqual(record["verifiedValues"]["bulkWriteOperatingRangeMv"]["value"],
                             dict(min=4500, max=5500))

    def test_status_commands_match_the_applicable_part(self):
        for model in ("PM25LD040", "PM25LV512", "PM25LV512A", "PM25LD040_", "PM25LV512_"):
            status = self.chips[model]["statusRegisters"]
            values = self.reviews[model]["verifiedValues"]
            self.assertEqual([r["readCommand"] for r in status["registers"]], ["05"])
            self.assertEqual(status["writeCommands"], values["statusWriteCommands"])
        for model in ("XM25QH64C/XM25QH64D", "XM25QH128C/XM25QH128D"):
            status = self.chips[model]["statusRegisters"]
            record = self.reviews[model]
            self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "15"])
            self.assertEqual([r["editableMask"] for r in status["registers"]], ["0C", "00", "00"])
            self.assertEqual(record["verifiedValues"]["statusWriteCommands"],
                             status["writeCommands"] + [dict(command="01", registers=[0, 1])])
            self.assertEqual(record["documents"][1]["pages"]["combinedStatusWrite"], 25)

    def test_xmc_same_id_does_not_select_security_size_or_protection_layout(self):
        for part in ("H16", "H32", "H64", "H128", "H256", "H512", "U256", "U512"):
            base = "XM25Q" + part
            model = base + "C/" + base + "D"
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                c, d = (facts["byModel"][base + suffix] for suffix in "CD")
                self.assertEqual(c["jedecId"], d["jedecId"])
                self.assertEqual(c["securityRegisters"]["bytesEach"], 256)
                self.assertEqual(d["securityRegisters"]["bytesEach"], 2048 if int(part[1:]) >= 256 else 1024)
                self.assertEqual(d["resetLatencyUs"]["whileErasing"], 12000)
                self.assertEqual(facts["maxTimeMs"]["chipErase"],
                                 max(c["maxTimeMs"]["chipErase"], d["maxTimeMs"]["chipErase"]))
                self.assertEqual(record["verifiedValues"]["statusWriteCommands"][-1],
                                 dict(command="01", registers=[0, 1]))
                if part.endswith("512"):
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertNotIn("uniqueIdBits", c)
                    self.assertEqual(c["uniqueIdConflict"]["commandTableBits"], 64)
                if part not in ("H64", "H128"):
                    status = self.chips[model]["statusRegisters"]
                    self.assertEqual(status["protocol"], "datasheet-only")
                    self.assertEqual(status["writeCommands"], [])
                    self.assertEqual([reg["readOnlyMask"] for reg in status["registers"]], ["FF"] * 3)
                    self.assertEqual(status["registers"][2]["bits"][2], "")
        u256 = self.reviews["XM25QU256C/XM25QU256D"]["protocolFacts"]["byModel"]
        self.assertNotIn("wpSelection", u256["XM25QU256C"])
        self.assertEqual(u256["XM25QU256D"]["wpSelection"]["command"], "68")
        h256 = self.reviews["XM25QH256C/XM25QH256D"]["protocolFacts"]
        self.assertEqual(h256["byModel"]["XM25QH256D"]["dedicatedBlockErase32K"], "5C")
        self.assertNotIn("blockErase32K", h256["dedicated4Byte"])

    def test_xmc_qu_and_lu_share_id_but_not_security_area_or_erase_reset_time(self):
        model = "XM25QU64C/XM25LU64C"
        record = self.reviews[model]
        self.assertEqual(record["verifiedValues"]["voltageOperatingRangeMv"], dict(min=1650, max=1950))
        facts = record["protocolFacts"]
        qu, lu = (facts["byModel"][part] for part in model.split("/"))
        self.assertEqual(qu["jedecId"], lu["jedecId"])
        self.assertEqual((qu["uniqueIdBits"], lu["uniqueIdBits"]), (64, 128))
        self.assertEqual((qu["securityRegisters"]["bytesEach"], lu["securityRegisters"]["bytesEach"]), (256, 1024))
        self.assertEqual(lu["resetLatencyUs"]["whileErasing"], 1500)
        self.assertNotIn("resetLatencyUs", facts)
        self.assertEqual(facts["maxTimeMs"]["sectorErase"], 400)
        self.assertEqual(lu["maxTimeMs"]["sectorErase"], 300)

    def test_xmc_c_die_reserved_s18_and_grade_limits(self):
        for part in ("W16C", "W32C", "U16C", "U32C", "U32CH", "H32CH"):
            model = "XM25Q" + part
            with self.subTest(model=model):
                record = self.reviews[model]
                sr3 = self.chips[model]["statusRegisters"]["registers"][2]
                self.assertEqual((sr3["bits"][2], sr3["editableMask"]), ("", "00"))
                self.assertEqual(record["verifiedValues"]["statusBitAccess"]["18"], "reserved")
                facts = record["protocolFacts"]
                self.assertEqual(facts["maxTimeMs"]["sectorErase"], 700 if "16" in part else 500)
                self.assertEqual(facts["maxTimeMs"]["pageProgram"], 3 if part.startswith("U") else 5)
                if not part.startswith("U"):
                    self.assertEqual(facts["maxPageProgramMsByGrade"], {"I": 3, "P": 5})
        facts = self.reviews["XM25QW256C"]["protocolFacts"]
        self.assertEqual((facts["enter4Byte"], facts["exit4Byte"]), ("B7", "E9"))
        self.assertEqual(facts["dedicated4Byte"], dict(read="13", fastRead="0C", pageProgram="12",
                                                       sectorErase="21", blockErase64K="DC"))

    def test_xmc_c_ordering_prefix_does_not_override_unconfirmed_legacy_id(self):
        for part in ("H32CH", "U32CH", "H64CH", "U64CH", "H128CH", "U128CH"):
            model = "XM25Q" + part
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["verifiedValues"]["physicalModel"], model[:-1])
                self.assertEqual(record["verifiedValues"]["package"], "H: SOP 208 mil, 8 leads")
                status = self.chips[model]["statusRegisters"]
                if part == "U128CH":
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertNotIn("idMatch", record["reviewedFields"])
                    self.assertEqual(record["identificationDiscrepancy"]["datasheet"], "204118")
                    self.assertEqual(self.chips[model]["idMatch"][0]["value"], "205018")
                    self.assertEqual(status["writeCommands"], [])
                    self.assertEqual(status["registers"][0]["bits"][5:], ["", "", ""])
                else:
                    self.assertEqual(record["verifiedValues"]["jedecId"], self.chips[model]["idMatch"][0]["value"])
                    self.assertEqual([reg["readCommand"] for reg in status["registers"]], ["05", "35", "15"])

    def test_xmc_b_series_function_register_and_address_modes(self):
        for part, jedec, reset_us in (("H64B", "206017", 35), ("H128B", "206018", 100),
                                     ("U64B", "205017", 100), ("U128B", "205018", 30),
                                     ("H256B", "206019", 35), ("U256B", "207019", 35)):
            model = "XM25Q" + part
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["idMatch"], [dict(value=jedec, mask="FFFFFF")])
                self.assertEqual(record["documents"][0]["model"], model)
                status, facts = chip["statusRegisters"], record["protocolFacts"]
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual(status["writeCommands"], [])
                sr, fr = status["registers"]
                self.assertEqual((sr["readCommand"], fr["readCommand"], facts["enterQpi"]), ("05", "48", "35"))
                self.assertEqual(sr["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "QE", "SRWD"])
                self.assertEqual(fr["bits"][1:], ["TBS", "PSUS", "ESUS", "IRL0", "IRL1", "IRL2", "IRL3"])
                self.assertEqual(fr["bits"][0], "" if part in ("H64B", "H128B") else "RESET# Disable")
                self.assertEqual(facts["maxTimeUs"]["softwareResetRecovery"], reset_us)
                if part.endswith("256B"):
                    self.assertEqual((facts["enter4Byte"], facts["exit4Byte"]), ("B7", "29"))
                    self.assertEqual(facts["dedicated4Byte"], dict(read="13", fastRead="0C", pageProgram="12",
                                     eraseByBytes={"4096": "21", "32768": "5C", "65536": "DC"}))
                else:
                    self.assertEqual(facts["addressBytes"], 3)
                    self.assertNotIn("dedicated4Byte", facts)
                if part in ("U64B", "H256B", "U256B"):
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertIn("P_ERR", record["remainingFields"][0])
                elif part == "U128B":
                    self.assertEqual(facts["readParameters"]["extendedBitsLowFirst"][:5], [""] * 5)

    def test_xmc_small_b_parts_use_their_own_spi_table_and_revision_history(self):
        for part in ("H10B", "H20B", "H40B", "H80B", "U41B", "U80B"):
            model = "XM25Q" + part
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                record = self.reviews[model]
                verified = record["verifiedValues"]
                sr2 = status["registers"][1]
                self.assertEqual((sr2["bits"][0], sr2["bits"][2]), ("", ""))
                self.assertIn(dict(command="01", registers=[0, 1, 2]), verified["statusWriteCommands"])
                if part.startswith("U"):
                    self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])
                    self.assertEqual([op["command"] for op in verified["qpiAdditionalStatusWriteCommands"]],
                                     ["31", "11"])
                    self.assertEqual(record["protocolFacts"]["maxLowPowerFastReadHz"], 80000000)
                else:
                    self.assertEqual(status["writeCommands"], [])
                    self.assertEqual(record["protocolFacts"]["maxQuadIoHzHfmOff"],
                                     60000000 if part == "H80B" else 80000000)
                    if part in ("H40B", "H80B"):
                        self.assertEqual(record["documents"][0]["pages"]["srp1Removal"], 62)
                    else:
                        self.assertEqual(record["status"], "fields-reviewed")
                        self.assertIn("SR2[0]", record["remainingFields"][0])

    def test_xmc_generation_specific_status_commands(self):
        for model, commands in (("XM25QH32B", ["05", "35", "15"]),
                                 ("XM25QH64A", ["05", "09", "95"]),
                                 ("XM25QH128A", ["05", "09", "95"]),
                                 ("XM25QH80B", ["05", "35", "15"])):
            chip, record = self.chips[model], self.reviews[model]
            status = chip["statusRegisters"]
            self.assertEqual(record["status"], "reviewed")
            self.assertEqual(status["protocol"], "datasheet-only")
            self.assertEqual(status["writeCommands"], [])
            self.assertEqual([r["readCommand"] for r in status["registers"]], commands)
            self.assertEqual(chip["voltageMv"]["selected"], 0)
            self.assertNotIn("profile", chip)
        for model in ("XM25QH64A", "XM25QH128A"):
            self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][6], "EBL")
            self.assertEqual(self.chips[model]["statusRegisters"]["registers"][1]["bits"][0], "WIP")
            record = self.reviews[model]
            facts = record["protocolFacts"]
            self.assertEqual(facts["pageCount"], 65536 if model.endswith("128A") else 32768)
            self.assertEqual(facts["chipEraseAddressBytes"], 0)
            self.assertEqual((facts["suspend"], facts["resume"], facts["chipEraseSuspend"]), ("B0", "30", False))
            self.assertEqual(facts["uniqueIdBits"], 96)
        record = self.reviews["XM25QH32B"]
        self.assertEqual(self.chips["XM25QH32B"]["idMatch"], [dict(value="204016", mask="FFFFFF")])
        self.assertIn(dict(command="9F", mode="QPI", responseHex="206016"),
                      record["verifiedValues"]["idResponses"]["value"])
        self.assertEqual(record["protocolFacts"]["maxTimeMs"]["blockErase64K"], 2500)
        self.assertEqual(record["protocolFacts"]["eraseTimeByWearMs"]["below50000Cycles"]["sectorErase"], 700)
        record = self.reviews["XM25QH80B"]
        self.assertEqual(record["documents"][0]["path"], "datasheets/xmc/XM25QH80B_Ver.H.pdf")
        self.assertEqual(record["verifiedValues"]["geometry.capacityBytes"], 1048576)
        self.assertEqual(record["verifiedValues"]["jedecId"], "204014")
        self.assertEqual(self.reviews["XM25QU128C/XM25QU128D"]["status"], "pending")

    def test_xmc_a_series_application_notes_do_not_verify_qu64a_array(self):
        for model in ("XM25QH64A", "XM25QH128A", "XM25QU64A"):
            record = self.reviews[model]
            values = record["verifiedValues"]
            self.assertEqual(values["uniqueId"]["value"],
                             dict(command="5A", addressHex="000080", dummyBytes=1, dataBytes=12))
            self.assertEqual(values["quadRead"]["value"], dict(command="EB", hasQeBit=False))
            notes = [doc for doc in record["documents"] if doc.get("documentType") == "application note"]
            self.assertEqual([doc["model"] for doc in notes], [model] * 3)
            self.assertTrue(all(doc["url"].startswith("https://www.xmcwh.com/uploads/") for doc in notes))
        record = self.reviews["XM25QU64A"]
        values = record["verifiedValues"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertNotIn("protocolFacts", record)
        self.assertNotIn("idMatch", values)
        self.assertNotIn("geometry.capacityBytes", values)

    def test_xmc_ambiguous_suffixes_preserve_candidate_scope(self):
        record = self.reviews["XM25QH16x"]
        self.assertEqual(record["status"], "pending")
        for suffix, low_mv, uid_bits, area in (("B", 2700, 64, 256), ("C", 2300, 64, 256), ("D", 2300, 128, 1024)):
            candidate = record["candidateModelFacts"]["XM25QH16" + suffix]
            self.assertFalse(candidate["appliedToCatalog"])
            facts = candidate["facts"]
            self.assertEqual(facts["idResponses"][0]["responseHex"], "204015")
            self.assertEqual(facts["voltageMv"]["min"], low_mv)
            self.assertEqual(facts["uniqueIdBits"], uid_bits)
            self.assertEqual(facts["securityRegisters"]["bytesEach"], area)
            self.assertEqual(facts["statusBitsLowFirst"][1][2], "LB0" if suffix == "B" else "")
        record = self.reviews["XM25QU128C/XM25QU128D"]
        self.assertEqual(list(record["modelVariantFacts"]), ["XM25QU128C"])
        self.assertNotIn("protocolFacts", record)
        c = record["modelVariantFacts"]["XM25QU128C"]["facts"]["protocolFacts"]
        self.assertEqual(c["uniqueIdBits"], 64)
        self.assertEqual(c["securityRegisters"]["bytesEach"], 256)

    def test_sst_suffix_facts_remain_candidates(self):
        record = self.reviews["SST25LF080(A)"]
        self.assertEqual(record["status"], "pending")
        self.assertEqual(list(record["candidateModelFacts"]), ["SST25LF080A"])
        candidate = record["candidateModelFacts"]["SST25LF080A"]["facts"]
        self.assertEqual(candidate["idMatch.value"], "BF80")
        self.assertEqual(candidate["operatingVoltageMv"]["value"], dict(min=3000, max=3600))
        for model, member in (("SST49LF002A/B", "SST49LF002A"), ("SST49LF003A/B", "SST49LF003A")):
            record = self.reviews[model]
            self.assertEqual(record["status"], "pending")
            self.assertEqual(list(record["candidateModelFacts"]), [member])
            facts = record["candidateModelFacts"][member]["facts"]
            self.assertEqual(facts["parallelIdentification"]["value"]["deviceId"],
                             "57" if member.endswith("002A") else "1B")
            self.assertEqual(facts["parallelIdentification"]["value"]["transport"], "parallel software-ID bus cycles")
            self.assertFalse(record["reviewedFields"])

    def test_ti_tms29f002_boot_variants_and_source_conflicts(self):
        for model, code, layout in [
            ("TMS29F002RB", "34", [16384, 8192, 8192, 32768] + [65536] * 3),
            ("TMS29F002RT", "B0", [65536] * 3 + [32768, 8192, 8192, 16384]),
        ]:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(chip["geometry"], dict(capacityBytes=262144, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="0100" + code, mask="FFFFFF")])
                self.assertEqual(facts["identification"]["deviceEquivalentCode"], code)
                self.assertEqual(facts["eraseGeometry"]["sectorBytesAscending"], layout)
                self.assertEqual(sum(layout), 262144)
                self.assertEqual(facts["erasePolicy"]["sectorSelectionWindowUs"], 50)
                self.assertEqual(facts["erasePolicy"]["eraseSuspendMaxUs"], 15)
                self.assertTrue(facts["commands"]["sectorEraseOtherCommandsAbortAndInvalidateSelectedSectors"])
                self.assertTrue(facts["status"]["recheckCompletionAfterDq5BeforeFailure"])
                self.assertEqual(facts["writeTiming"]["ceControlled"]["dataHoldMinNs"], [45, 50, 50])
                self.assertEqual(facts["operationTiming"]["ceControlledTable"]["sectorEraseMinMs"], 1000)
                self.assertEqual(facts["operationTiming"]["weControlledTable"]["chipEraseMaxMs"], 30000)
                self.assertEqual(facts["operationTiming"]["ceControlledTable"]["chipEraseMaxMs"], 60000)
                self.assertEqual(facts["operationTiming"]["performanceTable"]["programMaxUs"], 3600)
                self.assertEqual(facts["protection"]["protect"]["maxPulseCount"], 25)
                self.assertEqual(facts["protection"]["unprotect"]["maxPulseCount"], 1000)
                self.assertTrue(facts["protection"]["unprotect"]["allSectorsMustBeProtectedFirst"])
                self.assertEqual(facts["ordering"]["enduranceCodes"], dict(C=100000, B=10000))
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(len(record["remainingFields"]), 2)
                self.assertEqual(len(record["verification"]["sourceConflicts"]), 3)
                self.assertFalse(record["verification"]["executorProfileConfigured"])
                self.assertNotIn("profile", chip)

    def test_hyundai_hy29f002_boot_versions_reset_and_voltage_conditions(self):
        for model, device, blocks, version in (
            ("HY29F002B", "34", [16384, 8192, 8192, 32768] + [65536] * 3,
             "Preliminary Revision 4, January 2000"),
            ("HY29F002T", "B0", [65536] * 3 + [32768, 8192, 8192, 16384],
             "Revision 4.1, May 2001"),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(chip["geometry"], dict(capacityBytes=262144, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="AD00" + device, mask="FFFFFF")])
                self.assertEqual(facts["eraseGeometry"]["sectorBytesAscending"], blocks)
                self.assertEqual(sum(blocks), chip["geometry"]["capacityBytes"])
                self.assertEqual(facts["commands"]["decodedCommandAddressBits"], [0, 10])
                self.assertEqual(facts["hardwareReset"]["pulseLowMinNs"], 500)
                self.assertEqual(facts["hardwareReset"]["activeAlgorithmReadyMaxUs"], 20)
                self.assertEqual(facts["hardwareReset"]["highBeforeReadMinNs"], 50)
                self.assertEqual(facts["protection"]["temporaryUnprotectHighVoltagePin"], "RESET#")
                self.assertEqual(facts["protection"]["unprotectPulseMinMs"], 100)
                self.assertEqual(facts["erasePolicy"]["sectorSelectionWindowMinUs"], 50)
                self.assertEqual(facts["erasePolicy"]["eraseSuspendMaxUs"], 20)
                self.assertEqual(facts["operationTiming"]["chipEraseMaxMs"], 55000)
                self.assertEqual(facts["operationTiming"]["weTableHigherVoltageSpeed"], "45")
                self.assertEqual(facts["operationTiming"]["ceTableHigherVoltageSpeed"], "55")
                self.assertEqual(record["documents"][0]["version"], version)
                self.assertEqual(len(record["verification"]["sourceConflicts"]), 2)
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)
        bottom = self.reviews["HY29F002B"]["protocolFacts"]
        top = self.reviews["HY29F002T"]["protocolFacts"]
        self.assertIn("P", bottom["ordering"]["packageCodes"])
        self.assertNotIn("P", top["ordering"]["packageCodes"])
        self.assertEqual(set(top["ordering"]["temperatureCodes"]), {"blank"})
        self.assertEqual(set(bottom["ordering"]["temperatureCodes"]), {"blank", "I", "E"})

    def test_hyundai_hy29f040a_revision_specific_limits(self):
        chip, record = self.chips["HY29F040A"], self.reviews["HY29F040A"]
        facts = record["protocolFacts"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="AD00A4", mask="FFFFFF")])
        self.assertEqual(facts["eraseGeometry"]["sectorBytesAscending"], [65536] * 8)
        self.assertEqual(facts["commands"]["program"][:3],
                         [["555", "AA"], ["2AA", "55"], ["555", "A0"]])
        self.assertTrue(facts["erasePolicy"]["internalPreprogramAllZero"])
        self.assertEqual(facts["erasePolicy"]["sectorSelectionWindowTypicalUs"], 50)
        self.assertEqual(facts["erasePolicy"]["eraseSuspendMaxUs"], 20)
        self.assertEqual(facts["protection"]["unprotectPulseMinMs"], 100)
        self.assertEqual(facts["electrical"]["supplyMv"], dict(min=4500, max=5500))
        self.assertEqual(facts["electrical"]["cmosStandbyCurrentMaxUa"], 5)
        self.assertEqual(facts["readTiming"]["speedCodes"], ["55", "70", "90", "12"])
        self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 300)
        self.assertEqual(facts["operationTiming"]["chipEraseMaxMs"], 64000)
        self.assertTrue(facts["operationTiming"]["eraseTimesExcludeInternalPreprogramming"])
        historical = record["historicalVersionFacts"]
        self.assertEqual(historical["speed55SupplyMv"], dict(min=4750, max=5250))
        self.assertEqual(historical["cmosStandbyCurrentMaxMa"], 5)
        self.assertEqual(historical["operationTimingAsPrinted"]["chipEraseMaxMs"], 120000)
        self.assertEqual(record["documents"][1]["pageCount"], 37)
        self.assertEqual(record["documents"][1]["version"], "Revision 2.1, October 2000")
        self.assertEqual(record["verification"]["sourceConflicts"][0]["field"], "ceHighVoltageUnprotect")
        self.assertNotIn("profile", chip)
        self.assertNotIn("timeoutsMs", chip)

    def test_mosel_v29c_boot_geometry_identification_and_mode_conflicts(self):
        for family, capacity, revision in (
            ("V29C51000", 65536, "0.5"), ("V29C51400", 524288, "1.5"),
        ):
            large = family == "V29C51400"
            for suffix, device in (("B", "B3" if large else "A0"), ("T", "13" if large else "00")):
                with self.subTest(model=family + suffix):
                    chip, record = self.chips[family + suffix], self.reviews[family + suffix]
                    facts = record["protocolFacts"]
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertEqual(chip["geometry"],
                                     dict(capacityBytes=capacity, pageBytes=0 if large else 1))
                    self.assertEqual(chip["idMatch"], [dict(value="4000" + device, mask="FFFFFF")])
                    self.assertEqual(record["documents"][0]["version"],
                                     f"Preliminary Revision {revision}, October 2000")
                    self.assertEqual(facts["programPolicy"]["unitBytes"], [1, 2] if large else 1)
                    self.assertEqual(facts["commands"]["incompleteSequenceRecoveryExample"],
                                     [["5555", "FF"]])
                    self.assertFalse(facts["commands"]["incompleteSequenceResetFeatureDocumented"])
                    self.assertEqual(facts["completionPolicy"]["dataPollingBit"], 7)
                    self.assertEqual(facts["completionPolicy"]["toggleBit"], 6)
                    self.assertEqual(facts["operationTiming"]["programMaxUs"], 20)
                    self.assertEqual(facts["operationTiming"]["sectorEraseMaxMs"], 10)
                    self.assertTrue(facts["operationTiming"]["chipEraseMaximumNotSpecified"])
                    self.assertEqual(facts["operationTiming"]["chipEraseTypicalMs"], 2000 if large else 500)
                    self.assertEqual(facts["writeTiming"]["wePulseHighMinNs"],
                                     [20, 30, 35] if large else [20, 35, 38])
                    self.assertEqual(facts["readTiming"]["outputDisableMaxNs"], [20, 20, 30])
                    self.assertFalse(record["verification"]["executorProfileConfigured"])
                    self.assertNotIn("profile", chip)
                    self.assertNotIn("timeoutsMs", chip)
                    conflicts = {item["field"] for item in record["verification"]["sourceConflicts"]}
                    self.assertIn("eraseGeometry", conflicts)
                    if large:
                        self.assertEqual(facts["commands"]["word"]["program"][:3],
                                         [["5555", "AA"], ["2AAA", "55"], ["5555", "A0"]])
                        self.assertEqual(facts["commands"]["byte"]["program"][:3],
                                         [["AAAA", "AA"], ["5555", "55"], ["AAAA", "A0"]])
                        self.assertIsNone(facts["interface"]["organizationSelected"])
                        self.assertEqual(facts["interface"]["byteModeLsbAddressPin"], "I/O15(A-1)")
                        self.assertEqual(facts["eraseGeometry"]["featureSectorBytes"], 1024)
                        self.assertEqual(facts["eraseGeometry"]["proseSectorBytes"], 512)
                        self.assertEqual(facts["identification"]["autoselectTableDevice"], device)
                        self.assertEqual(facts["protection"]["disableControls"]["CE#"], "VH")
                        self.assertIn("ceHighVoltageUnprotect", conflicts)
                        self.assertIn("bootProtectionReadAddress", conflicts)
                        self.assertTrue(record["selectionSettings"]["idMatchFullyVerified"])
                    else:
                        self.assertEqual(facts["commands"]["byte"]["program"][:3],
                                         [["5555", "AA"], ["2AAA", "55"], ["5555", "A0"]])
                        self.assertEqual(facts["eraseGeometry"]["featureSectorCount"], 128)
                        self.assertEqual(facts["eraseGeometry"]["proseSectorCount"], 256)
                        self.assertEqual(facts["identification"]["commandTableManufacturer"], "40")
                        self.assertEqual(facts["identification"]["autoselectTableManufacturer"], "A0")
                        self.assertIn("identification", conflicts)
                        self.assertIn("lowVccProgramInhibitMv", conflicts)
                        self.assertFalse(record["selectionSettings"]["idMatchFullyVerified"])
                        self.assertNotIn("idMatch", record["reviewedFields"])
                        self.assertNotIn("readId.device", record["verifiedValues"])
                        self.assertEqual(facts["protection"]["lowVccProgramInhibitFeatureMv"], 3200)
                        self.assertEqual(facts["protection"]["lowVccProgramInhibitProseMv"], 2500)

    def test_mosel_v29lc_byte_program_and_model_specific_limits(self):
        for model, capacity, device, status in (
            ("V29LC51000", 65536, "20", "fields-reviewed"),
            ("V29LC51001", 131072, "60", "fields-reviewed"),
            ("V29LC51002", 262144, "82", "reviewed"),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                largest = model.endswith("002")
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="4000" + device, mask="FFFFFF")])
                self.assertEqual(record["status"], status)
                self.assertEqual(facts["eraseGeometry"]["sectorBytes"], 512)
                self.assertEqual(facts["eraseGeometry"]["sectorCount"], capacity // 512)
                self.assertEqual(facts["commands"]["program"],
                                 [["5555", "AA"], ["2AAA", "55"], ["5555", "A0"], ["PA", "PD"]])
                self.assertEqual(facts["commands"]["incompleteSequenceRecovery"], [["5555", "FF"]])
                self.assertFalse(facts["commands"]["incompleteSequenceResetFeatureDocumented"])
                self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 30)
                self.assertEqual(facts["operationTiming"]["sectorEraseMaxMs"], 10)
                self.assertEqual(facts["readTiming"]["oeAccessMaxNs"], 45 if largest else 40)
                self.assertEqual(facts["readTiming"]["outputDisableMaxNs"], 40 if largest else 20)
                self.assertEqual(facts["writeTiming"]["wePulseHighMinNs"], 30 if largest else 35)
                self.assertTrue(facts["completionPolicy"]["dataPollingOrToggleStatusNotSpecified"])
                self.assertFalse(record["verification"]["executorProfileConfigured"])
                self.assertNotIn("profile", chip)
                self.assertNotIn("timeoutsMs", chip)
                if largest:
                    self.assertEqual(facts["operationTiming"]["chipEraseProseMaxMs"], 3000)
                    self.assertFalse(record["remainingFields"])
                else:
                    self.assertEqual(facts["operationTiming"]["chipEraseProseDurationMs"], 500)
                    self.assertEqual(facts["operationTiming"]["chipEraseAcTableTypicalMs"], 2000)
                    self.assertEqual(facts["protection"]["lowVccProgramInhibitFeatureMv"], 3200)
                    self.assertEqual(facts["protection"]["lowVccProgramInhibitProseMv"], 2500)
                    self.assertEqual(len(record["verification"]["sourceConflicts"]), 2)

    def test_bright_bm29f040_full_unlock_address_and_partial_review(self):
        chip, record = self.chips["BM29F040"], self.reviews["BM29F040"]
        facts = record["protocolFacts"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="AD0040", mask="FFFFFF")])
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(facts["eraseGeometry"]["sectorBytesAscending"], [65536] * 8)
        self.assertEqual(facts["commands"]["program"],
                         [["5555", "AA"], ["2AAA", "55"], ["5555", "A0"], ["PA", "PD"]])
        self.assertEqual(facts["commands"]["decodedCommandAddressBits"], [0, 14])
        self.assertFalse(facts["commands"]["reduced555And2aaAddressesSupported"])
        self.assertFalse(facts["erasePolicy"]["internalPreprogrammingPerformed"])
        self.assertEqual(facts["erasePolicy"]["sectorSelectionWindowProseUs"], 80)
        self.assertEqual(facts["erasePolicy"]["sectorStartDelayProseUs"], 100)
        self.assertEqual(facts["erasePolicy"]["suspendRangeUs"], dict(min=0.1, max=70))
        self.assertEqual(facts["readTiming"]["cycleMinNs"], [70, 90, 120, 150])
        self.assertEqual(facts["writeTiming"]["weControlledDataSetupMinNs"], [30, 45, 50, 55])
        self.assertEqual(facts["writeTiming"]["ceControlledDataSetupMinNs"], [30, 45, 50, 50])
        self.assertEqual(facts["operationTiming"]["eraseMaxMs"], 30000)
        self.assertTrue(facts["operationTiming"]["programMaximumNotSpecified"])
        self.assertFalse(facts["protection"]["detailedProcedureObtained"])
        self.assertEqual(facts["reliability"]["minimumEraseProgramCycles"], 10000)
        self.assertEqual(facts["reliability"]["typicalEraseProgramCycles"], 100000)
        self.assertFalse(record["verification"]["executorProfileConfigured"])
        self.assertNotIn("profile", chip)
        self.assertNotIn("timeoutsMs", chip)
        self.assertEqual(record["documents"][0]["versionPages"], [1, 29])
        self.assertEqual(len(record["verification"]["sourceConflicts"]), 6)
        self.assertTrue(any("Programmers Guide" in field for field in record["remainingFields"]))

    def test_amic_a29040b_byte_program_and_speed_conditions(self):
        chip, record = self.chips["A29040B"], self.reviews["A29040B"]
        facts = record["protocolFacts"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="370086", mask="FFFFFF")])
        self.assertEqual(facts["identification"]["continuation"], "7F")
        self.assertEqual(facts["commands"]["autoSelect"], [["555", "AA"], ["2AA", "55"], ["555", "90"]])
        self.assertEqual(facts["eraseGeometry"]["sectorBytesAscending"], [65536] * 8)
        self.assertEqual(facts["erasePolicy"]["eraseSuspendMaxUs"], 30)
        self.assertEqual(facts["erasePolicy"]["sectorSelectionWindowUs"], 50)
        self.assertTrue(facts["status"]["recheckCompletionAfterDq5BeforeFailure"])
        self.assertEqual(facts["operationTiming"]["maximumConditions"]["speed55SupplyMv"], 4750)
        self.assertEqual(chip["voltageMv"]["selected"], 4500)
        self.assertEqual(facts["operationTiming"]["performanceTable"]["byteProgramMaxUs"], 300)
        self.assertEqual(facts["operationTiming"]["performanceTable"]["chipEraseMaxMs"], 64000)
        self.assertEqual(facts["operationTiming"]["performanceTable"]["chipEraseTypicalMs"], 16000)
        self.assertEqual(facts["operationTiming"]["typicalConditions"]["enduranceCycles"], 10000)
        self.assertEqual(facts["ordering"]["speedCodes"], ["55", "70"])
        self.assertEqual(facts["status"]["toggleReadControl"], "OE# and CE#")
        self.assertEqual(record["historicalVersionFacts"]["eraseSuspendMaxUs"], 20)
        self.assertEqual(facts["identification"]["hardwareA9VidDcTableMv"], dict(min=10500, max=12500))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(len(record["remainingFields"]), 3)
        self.assertEqual(record["verification"]["sourceConflicts"][0]["field"], "hardwareVidMinimumMv")
        self.assertFalse(record["verification"]["executorProfileConfigured"])
        self.assertNotIn("profile", chip)

    def test_sharp_lh28_bottom_boot_and_permanent_lock(self):
        model = "LH28F008BJT-BTLZ1"
        chip, record = self.chips[model], self.reviews[model]
        facts = record["protocolFacts"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=1048576, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="B000ED", mask="FFFFFF")])
        self.assertEqual((record["status"], record["remainingFields"]), ("reviewed", []))
        self.assertEqual(facts["eraseGeometry"]["blockBytesAscending"], [8192] * 8 + [65536] * 15)
        self.assertEqual(sum(facts["eraseGeometry"]["blockBytesAscending"]), 1048576)
        self.assertEqual(facts["commands"]["setPermanentLock"], [["X", "60"], ["X", "F1"]])
        self.assertTrue(facts["protection"]["permanentLockCannotClear"])
        self.assertTrue(facts["protection"]["wpDoesNotProtectParameterOrMainBlocks"])
        self.assertEqual(facts["protection"]["wpBootProtectedBytes"], 16384)
        self.assertTrue(facts["erasePolicy"]["fullChipErasesUnlockedBlocksOnly"])
        self.assertFalse(facts["erasePolicy"]["fullChipSuspendSupported"])
        self.assertTrue(facts["erasePolicy"]["reissueReadStatusAfterSuspendRequired"])
        self.assertTrue(facts["programPolicy"]["zeroToZeroReprogramProhibited"])
        timing = facts["operationTiming"]
        self.assertEqual(timing["lowVccw"]["chipEraseMaxMs"], 114000)
        self.assertEqual(timing["lowVccw"]["byteProgramMaxUs"], 200)
        self.assertTrue(timing["highVccw"]["maximumOperationTimesNotSpecified"])
        self.assertFalse(facts["electrical"]["highVccwSelected"])
        self.assertEqual(facts["reset"]["activeOperationResetMaxUs"], 30)
        self.assertNotIn("profile", chip)

    def test_sharp_lhf_firmware_cycles_and_lock_commands(self):
        model = "LHF00L04"
        chip, record = self.chips[model], self.reviews[model]
        facts = record["protocolFacts"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=1048576, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="B000CF", mask="FFFFFF")])
        self.assertEqual(facts["eraseGeometry"]["blockBytesAscending"], [65536] * 15 + [8192] * 8)
        self.assertEqual(sum(facts["eraseGeometry"]["blockBytesAscending"]), 1048576)
        self.assertEqual(facts["interface"]["multiByteReadSizeBinary"],
                         {"0000": 1, "1000": 2, "1001": 8, "1010": 32, "1011": 128})
        self.assertEqual(facts["commands"]["setWholeBlockLock"], [["X", "60"], ["X", "BB"]])
        self.assertEqual(facts["commands"]["clearWholeBlockLock"], [["X", "60"], ["X", "DB"]])
        self.assertEqual(facts["commands"]["fullChipEraseInterface"], "A/A only")
        self.assertTrue(facts["protection"]["resetRestoresWholeDeviceLock"])
        self.assertEqual(facts["protection"]["bootSectorLockAddressesHex"],
                         ["F0002", "F2002", "F4002", "F6002", "F8002", "FA002", "FC002", "FE002"])
        self.assertEqual(facts["abort"]["assertFwh4MinClocks"], 4)
        self.assertEqual(facts["operationTiming"]["aaFullChipEraseMaxMs"], 200000)
        self.assertEqual(facts["operationTiming"]["wholeLockSetClearMaxUs"], 8)
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(len(record["remainingFields"]), 3)
        self.assertEqual({c["field"] for c in record["verification"]["sourceConflicts"]},
                         {"fwhRegisterAddressA22", "tblBootLockInteraction", "aaResetReleaseToWriteRowAddressUs"})
        self.assertNotIn("profile", chip)

    def test_sst49lf_ab_variant_program_units_and_interfaces(self):
        chip = self.chips["SST49LF004A/B"]
        record = self.reviews["SST49LF004A/B"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="BF0060", mask="FFFFFF")])
        self.assertEqual((record["status"], record["remainingFields"]), ("reviewed", []))
        a, b = (record["modelVariantFacts"]["SST49LF004" + suffix] for suffix in "AB")
        self.assertEqual(a["interfaces"]["supportedSerialCycles"], ["Firmware Memory"])
        self.assertEqual(b["interfaces"]["supportedSerialCycles"], ["Firmware Memory", "LPC Memory"])
        self.assertEqual(a["ordering"]["packageCodes"]["WH"], "TSOP32 8x14mm")
        self.assertEqual(b["ordering"]["packageCodes"]["EI"], "TSOP40 10x20mm")
        self.assertEqual(a["programPolicy"]["erasedRegionRequired"], "sector containing the target byte")
        self.assertEqual(b["programPolicy"]["erasedRegionRequired"], "target byte")
        for variant in (a, b):
            self.assertEqual(variant["programUnitBytes"], 1)
            self.assertEqual(variant["geometry"]["sectorCount"], 128)
            self.assertEqual(variant["geometry"]["overlayBlockCount"], 8)
            self.assertEqual(variant["commands"]["sectorErase"][-1], ["SA", "30"])
            self.assertEqual(variant["commands"]["blockErase"][-1], ["BA", "50"])
            self.assertEqual(variant["commands"]["chipEraseInterface"], "PP only")
            self.assertEqual(variant["identification"]["device"], "60")
            self.assertTrue(variant["identification"]["idIsSeparateAddressReads"])
            self.assertEqual(variant["reliability"]["enduranceMinimumCycles"], 10000)
        self.assertFalse(record["protocolFacts"]["executorProfileConfigured"])
        self.assertEqual(chip["clockHz"], 0)
        self.assertNotIn("profile", chip)

    def test_sst49lf_ab_variant_timing_and_protection(self):
        variants = self.reviews["SST49LF004A/B"]["modelVariantFacts"]
        for suffix, setup, delay, current, init in (("A", 50, 40, 24, 1000), ("B", 45, 60, 30, 1100)):
            with self.subTest(suffix=suffix):
                variant = variants["SST49LF004" + suffix]
                self.assertEqual(variant["parallelTiming"]["writeAddressSetupMinNs"], setup)
                self.assertEqual(variant["parallelTiming"]["dataPollDelayMinNs"], delay)
                self.assertEqual(variant["electrical"]["writeCurrentMaxMa"], current)
                self.assertEqual(variant["electrical"]["initHighMinMv"], init)
                self.assertEqual(variant["operationTiming"]["byteProgramMaxUs"], 20)
                self.assertEqual(variant["operationTiming"]["sectorEraseMaxMs"], 25)
                self.assertEqual(variant["operationTiming"]["ppChipEraseMaxMs"], 100)
                protection = variant["protection"]
                self.assertEqual(protection["lockRegisterDefaultHex"], "01")
                regions = protection["lockRegionsAscending"]
                self.assertEqual(sum(x["lengthBytes"] for x in regions), 524288)
                self.assertEqual(regions[0]["registerAddress"], "FFB80002")
                self.assertEqual(regions[-1]["registerAddress"], "FFBF0002")
                self.assertEqual(variant["reset"]["ppActiveChipEraseResetMaxUs"], 50)

    def test_sst49lf_uncovered_b_variants_preserve_a_only_scope(self):
        for number, capacity in (("002", 262144), ("003", 393216)):
            with self.subTest(number=number):
                record = self.reviews[f"SST49LF{number}A/B"]
                candidate = record["candidateModelFacts"][f"SST49LF{number}A"]["facts"]
                self.assertEqual(record["status"], "pending")
                self.assertFalse(record["reviewedFields"])
                self.assertNotIn("verifiedValues", record)
                self.assertEqual(candidate["memoryOrganization"]["value"], f"{capacity} x 8 bits")
                facts = candidate["protocolFacts"]
                regions = facts["protection"]["lockRegionsAscending"]
                self.assertEqual(sum(x["lengthBytes"] for x in regions), capacity)
                self.assertEqual(facts["programUnitBytes"], 1)
                self.assertEqual(facts["geometry"]["sectorCount"], capacity // 4096)
                self.assertTrue(any(f"SST49LF{number}B" in field for field in record["remainingFields"]))
                self.assertTrue(any("not accepted for B" in attempt["result"] for attempt in record["sourceAttempts"]))
                if number == "002":
                    self.assertEqual([x["lengthBytes"] for x in regions], [32768] * 6 + [49152, 16384])
                else:
                    self.assertEqual(facts["addressMapping"]["ppValidRangeHex"], dict(min="020000", max="07FFFF"))
                    self.assertEqual(regions[0]["startByte"], 131072)

    def test_atmel_grouped_models_preserve_revision_specific_commands(self):
        for model, candidate, identifier, capacity in (
            ("AT25DF641(A)", "AT25DF641A", "1F4800", 8388608),
            ("AT25F1024(A)", "AT25F1024A", "1F60", 131072),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["referenceModels"], [candidate[:-1], candidate])
                self.assertEqual(record["verifiedValues"]["geometry.capacityBytes"], capacity)
                self.assertNotIn("readId.command", record["reviewedFields"])
                self.assertEqual(list(record["candidateModelFacts"]), [candidate])
                facts = record["candidateModelFacts"][candidate]["facts"]
                self.assertEqual(facts, self.reviews[candidate]["verifiedValues"])
                self.assertEqual(facts["idMatch"]["value"], chip["idMatch"])
                self.assertEqual(facts["readId.transaction"]["value"]["responseHex"], identifier)
                self.assertEqual(facts["geometry.capacityBytes"]["value"], capacity)
                self.assertEqual(chip["statusRegisters"]["registers"], self.chips[candidate]["statusRegisters"]["registers"])
                self.assertTrue(record["documents"])
                self.assertEqual(chip["geometry"]["capacityBytes"], capacity)
        self.assertEqual(self.reviews["AT25F1024(A)"]["verifiedValues"]["readIdOpcodeByModel"],
                         {"AT25F1024": "15", "AT25F1024A": "15"})
        read = self.reviews["AT25F1024A"]["verifiedValues"]["readId.transaction"]["value"]
        self.assertEqual((read["opcode"], read["wireTransmitHex"], read["responseLength"]), ("15", "15", 2))
        status = self.chips["AT25DF641A"]["statusRegisters"]
        self.assertEqual([(r["readCommand"], r["readLength"], r["readByteIndex"]) for r in status["registers"]],
                         [("05", 2, 0), ("05", 2, 1)])
        self.assertEqual([cmd["command"] for cmd in status["writeCommands"]], ["01", "31"])

    def test_stacked_die_id_and_conditional_read_limits(self):
        chip = self.chips["ZD25Q512"]
        values = self.reviews["ZD25Q512"]["verifiedValues"]
        self.assertEqual(chip["idMatch"][0]["value"], "BA4020")
        self.assertEqual(values["singleDieIdentification"]["value"], "EF4019")
        self.assertFalse(values["singleDieIdentification"]["appliedToCatalog"])
        status = chip["statusRegisters"]
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertFalse(status["writeCommands"])
        self.assertEqual(status["registers"][2]["bits"][:3], ["ADS", "ADP", "WPS (OTP)"])
        self.assertNotIn("0B", values["readMaxHzByCommand"])
        self.assertEqual([(v["minSupplyMv"], v["maxSupplyMv"], v["maxClockHz"])
                          for v in values["fastReadMaxHzBySupply"]["value"]],
                         [(2700, 2900, 80000000), (3000, 3600, 100000000)])
        self.assertEqual(values["maxTimeMs"]["value"]["chipEraseSingleDie"], 120000)
        registers = self.chips["XT25Q16D"]["statusRegisters"]["registers"]
        self.assertEqual([reg["readCommand"] for reg in registers], ["05", "35", "15"])
        self.assertEqual((registers[1]["bits"][1], registers[1]["bits"][5]), ("QE", ""))
        xmc = self.reviews["XM25RU256C"]["verifiedValues"]
        self.assertTrue(xmc["rpmc"])
        self.assertEqual(xmc["securityArea"], dict(count=3, bytesEach=256, userOtpLocks=True))
        self.assertNotIn("voltageMv.operatingRange", xmc)
        self.assertEqual({v["max"] for v in xmc["voltageBySource"].values()}, {1950, 2000})

    def test_n25_voltage_codes_and_protection_bits(self):
        for model, ident in (("N25Q032A", "20BA16"), ("N25Q032..3E", "20BA16"),
                             ("N25Q064A", "20BA17"), ("N25Q064..3E", "20BA17"),
                             ("N25Q0U64A", "20BB17"), ("N25Q128..1E", "20BB18"),
                             ("N25Q0128A", "20BB18"), ("N25Q0U128A", "20BB18"), ("N25Q256..1E", "20BB19")):
            with self.subTest(model=model):
                values = self.reviews[model]["verifiedValues"]
                self.assertEqual(values["idMatch.value"], ident)
                self.assertEqual(values["voltageMv.operatingRange"]["min"], 2700 if ident[2:4] == "BA" else 1700)
                register = self.chips[model]["statusRegisters"]["registers"][0]
                self.assertEqual(register["bits"][5:], ["TB", "" if ident.endswith("16") else "BP3", "SRWD"])
                self.assertEqual((register["editableMask"], register["readOnlyMask"]), ("00", "FF"))
                self.assertEqual(self.chips[model]["statusRegisters"]["writeCommands"], [])
                access = values["statusBitAccess"]
                self.assertEqual(access["manufacturerWritableBits"],
                                 [2, 3, 4, 5, 7] if ident.endswith("16") else [2, 3, 4, 5, 6, 7])
                self.assertEqual(access["catalogEditableBits"], [])

    def test_m25p_legacy_signatures_are_not_jedec_ids(self):
        for model, code, page in (("M25P05", "10", 128), ("ST25P05", "10", 128),
                                  ("M25P10", "10", 128), ("ST25P10", "10", 128),
                                  ("M25P20-old", "11", 256), ("M25P40-old", "12", 256)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["verifiedValues"]["electronicSignature"],
                                 dict(command="AB", dummyBytes=3, value=code))
                self.assertEqual(chip["geometry"]["pageBytes"], page)
                self.assertEqual(chip["idMatch"], [])
                self.assertNotIn("readIdCommand", record["protocolFacts"])
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
                self.assertEqual(chip["statusRegisters"]["registers"][0]["editableMask"], "00")
        for density, ident in (("05", "202010"), ("10", "202011")):
            for model in (f"M25P{density}A", f"M25P{density}-A", f"ST25P{density}A"):
                chip = self.chips[model]
                self.assertEqual(chip["idMatch"], [dict(value=ident, mask="FFFFFF")])
                self.assertEqual(chip["geometry"]["pageBytes"], 256)
                self.assertEqual(chip["statusRegisters"]["registers"][0]["editableMask"], "0C")

    def test_m25p128_package_marking_and_process_timing(self):
        marked = self.reviews["M25P128_ST25P28V6G"]
        marking = marked["verifiedValues"]["packageMarking"]
        self.assertEqual((marking["value"], marking["processNm"], marking["stLogo"]), ("25P28V6G", 65, False))
        limits = self.reviews["M25P128"]["protocolFacts"]["timingLimits"]
        self.assertEqual(limits["65nm"], marked["protocolFacts"]["timingLimits"])
        self.assertEqual(limits["65nmNumonyxRev6"]["writeStatusAsPrinted"], "15 s")
        self.assertEqual(limits["65nm"]["writeStatusMaxMs"], 15)
        self.assertEqual(limits["130nm"]["writeStatusMaxMs"], 15)
        self.assertEqual((limits["65nm"]["pageProgramMaxMs"], limits["130nm"]["pageProgramMaxMs"]), (5, 7))

    def test_m25pe_process_specific_protection_and_erase(self):
        for model in ("M25PE10", "M25PE20", "M25PE40", "M25PE80"):
            with self.subTest(model=model):
                record = self.reviews[model]
                legacy = "T7Y" if model == "M25PE80" else "T7X"
                variants = record["protocolFacts"]["processVariants"]
                registers = record["verifiedValues"]["statusRegisters.byProcess"]
                self.assertEqual(self.chips[model]["statusRegisters"]["writeCommands"], [])
                self.assertEqual(registers[legacy]["writeCommands"], [])
                self.assertNotIn("subsectorEraseCommand", variants[legacy])
                self.assertEqual("bulkEraseCommand" in variants[legacy], legacy == "T7Y")
                self.assertEqual(variants["T9HX"]["subsectorEraseBytes"], 4096)
                self.assertEqual(variants["T9HX"]["writeStatusCommand"], "01")
                self.assertEqual(registers["T9HX"]["bits"][4], "" if model in ("M25PE10", "M25PE20") else "BP2")
        self.assertEqual(self.reviews["M25PE16"]["protocolFacts"]["timingLimits"]["bulkEraseMaxS"], 60)

    def test_m25px_dual_commands_and_timing(self):
        for model in ("M25PX80", "M25PX16", "M25PX32", "M25PX64"):
            facts = self.reviews[model]["protocolFacts"]
            self.assertEqual((facts["dualOutputFastReadCommand"], facts["dualInputFastProgramCommand"]), ("3B", "A2"))
            self.assertEqual(self.chips[model]["statusRegisters"]["registers"][0]["bits"][4:6], ["BP2", "TB"])
            self.assertEqual(facts["timingLimits"]["bulkEraseMaxS"], 160 if model == "M25PX64" else 80)
        limits = self.reviews["M25PX80"]["protocolFacts"]["timingLimits"]
        self.assertEqual((limits["pageProgramMaxMs"], limits["pageProgram256BytesMaxMsDateCode346AndLater"]), (5, 0.9))

    def test_m35080_temperature_and_eon_family_references(self):
        for suffix in ("3", "6", "3-6"):
            values = self.reviews["M35080-" + suffix]["verifiedValues"]
            self.assertEqual(values["temperatureOptionsC"], {
                code: {"min": -40, "max": 125 if code == "3" else 85} for code in suffix.split("-")})
            self.assertEqual(values["incrementalArea"]["lengthBytes"], 32)
            self.assertEqual(values["ordinaryWriteArea"]["offset"], 32)
        for density, code in ((32, "16"), (64, "17"), (128, "18")):
            values = self.reviews[f"EN25QA{density}"]["verifiedValues"]
            self.assertEqual(values["idMatch.value"], "1C60" + code)
            self.assertEqual(values["geometry.capacityBytes"], density * 131072)

    def test_micron_nand_generation_and_n25_voltage_facts(self):
        for model, capacity, device_id, spare, suffix in (
            ("MT29F1G01AAADD", 134217728, "12", 64, "AA"),
            ("MT29F1G01ABAFDSF", 134217728, "14", 128, "AB"),
            ("MT29F2G01AAAED", 268435456, "22", 64, "AA"),
            ("MT29F2G01ABAGDSF", 268435456, "24", 128, "AB"),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=2048))
                self.assertEqual(chip["idMatch"], [dict(value="2C" + device_id, mask="FFFF")])
                self.assertEqual(chip["statusRegisters"]["registers"][2]["bits"],
                                 ["OIP", "WEL", "E_Fail", "P_Fail", "ECCS0", "ECCS1", "ECCS2", "CRBSY"]
                                 if suffix == "AB" else
                                 ["OIP", "WEL", "E_Fail", "P_Fail", "ECC_Status[0]", "ECC_Status[1]", "", ""])
                self.assertEqual(record["verifiedValues"]["organization"]["value"]["oobBytesPerPage"], spare)
                self.assertEqual(record["verifiedValues"]["identification"]["value"]["dummyBytes"], 1)
        chip, record = self.chips["N25Q256A11"], self.reviews["N25Q256A11"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(chip["voltageMv"]["selected"], 0)
        self.assertEqual(chip["geometry"]["pageBytes"], 256)
        self.assertEqual(chip["statusRegisters"]["protocol"], "catalog-status-v1")
        self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
        self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "TB", "BP3", "SRWD"])
        self.assertEqual(record["verifiedValues"]["operatingVoltageRangeMv"]["value"],
                         dict(min=1700, max=2000))
        for model in ("MT25QU02GC", "MT25QU02G"):
            record = self.reviews[model]
            self.assertEqual(record["status"], "pending")
            self.assertFalse(record["reviewedFields"])
            self.assertEqual(list(record["candidateModelFacts"]), ["MT25QU02GCBB"])
            self.assertEqual(record["candidateModelFacts"]["MT25QU02GCBB"]["appliedToCatalog"], False)

    def test_fudan_eeprom_write_units_addressing_and_organization(self):
        self.assertEqual(self.chips["FM25Q32"]["idMatch"], [dict(value="A14016", mask="FFFFFF")])
        self.assertEqual(self.chips["FM25Q32"]["statusRegisters"]["protocol"], "datasheet-only")
        self.assertEqual(self.chips["FM25Q32"]["statusRegisters"]["writeCommands"], [])
        spi = {chip["model"]: (chip, record) for chip, record in zip(self.catalog["chips"], self.review["chips"])
               if chip["bus"] == "SPI_EEPROM" and chip["manufacturer"] == "Fudan"}
        for model, page in (("FM25080", 32), ("FM25160", 32), ("FM25320", 32),
                            ("FM25128", 64), ("FM25256", 64), ("FM25512", 128)):
            with self.subTest(model=model):
                chip, record = spi[model]
                self.assertEqual(chip["geometry"]["pageBytes"], page)
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["protocolFacts"]["maxClockAtSelectedSupplyHz"], 10000000)
                self.assertEqual(chip["idMatch"], [])
                self.assertNotIn("profile", chip)
        self.assertEqual(self.chips["FM24C32A"]["geometry"]["pageBytes"], 32)
        for model in ("FM24C02A", "FM24C02B", "FM24C02C"):
            with self.subTest(model=model):
                self.assertEqual(self.chips[model]["geometry"]["pageBytes"], 8)
                self.assertEqual(self.reviews[model]["status"], "reviewed")
                self.assertEqual(self.reviews[model]["protocolFacts"]["maxClockHz"],
                                 400000 if model == "FM24C02C" else 1000000)
        banked = self.reviews["FM24C08A"]["protocolFacts"]
        self.assertEqual((banked["bankAddressBits"], banked["bankBytes"]), (2, 256))
        for model, selector in (("FM24C32D", "01"), ("FM24C64D", "x1"), ("FM24C512D", "x1")):
            uid = self.reviews[model]["verifiedValues"]["deviceIdentification"]["value"]["uid"]
            self.assertEqual((uid["bits"], uid["wordAddressBits10to9"]), (128, selector))
        address_rules = [self.reviews[model]["verifiedValues"]["deviceAddress"]["value"]
                         for model in ("FM24C02A", "FM24C02B", "FM24C02C")]
        self.assertEqual(len({json.dumps(rule, sort_keys=True) for rule in address_rules}), 3)
        for model in ("FM93C46A", "FM93C56A", "FM93C66A"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"]["pageBytes"], 0)
                self.assertEqual(record["status"], "reviewed")
                organization = record["verifiedValues"]["organization"]["value"]
                self.assertIn("x8", organization)
                self.assertIn("x16", organization)
        facts = self.reviews["FM93C56A"]["protocolFacts"]
        self.assertEqual(facts["writeAddressBitsByOrganization"], {"8": 9, "16": 8})
        self.assertEqual(facts["ignoredAddressBitByOrganization"], {"8": 8, "16": 7})

    def test_eon_lv040_original_and_a_variant_commands_and_timing(self):
        chip, record = self.chips["EN29LV040(A)"], self.reviews["EN29LV040(A)"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=1))
        self.assertEqual(chip["idMatch"], [dict(value="7F1C004F", mask="FFFFFFFF")])
        facts = record["protocolFacts"]
        self.assertEqual(facts["geometry"]["sectorBytesAscending"], [65536] * 8)
        self.assertEqual(facts["identification"]["manufacturerReadOffsetsHex"], ["000", "100"])
        self.assertEqual(facts["identification"]["manufacturerValuesHex"], ["7F", "1C"])
        self.assertEqual(facts["identification"]["deviceValueHex"], "4F")
        self.assertEqual(facts["identification"]["catalogZeroPaddingHex"], "00")
        self.assertEqual(facts["commands"]["program"],
                         [["555", "AA"], ["2AA", "55"], ["555", "A0"], ["PA", "PD"]])
        self.assertFalse(facts["erasePolicy"]["multipleSectorSelectionCommandsSupported"])
        self.assertTrue(facts["completionPolicy"]["recheckToggleAfterDq5High"])
        self.assertFalse(facts["protection"]["detailedProcedureObtained"])
        self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 300)
        self.assertTrue(facts["operationTiming"]["eraseTimesExcludeInternalPreprogramming"])
        variants = record["modelVariantFacts"]
        self.assertEqual(variants["EN29LV040"]["ordering"]["speedCodes"], ["45R", "55R", "70", "90"])
        self.assertEqual(variants["EN29LV040A"]["ordering"]["speedCodes"], ["45R", "55R", "70"])
        self.assertIn("unlockBypassEntry", variants["EN29LV040"]["commands"])
        self.assertNotIn("unlockBypassEntry", facts["commands"])
        self.assertFalse(variants["EN29LV040A"]["unlockBypassDocumented"])
        self.assertEqual({item["field"] for item in record["verification"]["sourceConflicts"]},
                         {"sectorAddressBits", "readTimingSupply", "unlockBypassCompatibility"})
        self.assertFalse(record["verification"]["executorProfileConfigured"])

    def test_eon_gl128_revision_l_id_geometry_and_unresolved_source_rules(self):
        chip, record = self.chips["EN29GL128"], self.reviews["EN29GL128"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(chip["idMatch"], [dict(value="7F1C7E2101", mask="FFFFFFFFFF")])
        self.assertEqual(chip["geometry"], dict(capacityBytes=16777216, pageBytes=0))
        self.assertEqual(record["documents"][0]["version"], "Revision L, June 5, 2012")
        self.assertEqual(len(record["documents"]), 6)
        facts = record["protocolFacts"]
        self.assertEqual(facts["identification"]["deviceWordValuesHex"], ["227E", "2221", "2201"])
        self.assertFalse(facts["identification"]["highVoltageA9AutoselectSupported"])
        self.assertEqual(facts["geometry"]["sectorBytesAscending"], [131072] * 128)
        self.assertEqual((facts["geometry"]["pageReadBytes"], facts["geometry"]["writeBufferFeatureBytes"]),
                         (16, 64))
        self.assertEqual(facts["programPolicy"]["commandTableCountMaximumAsPrinted"], 31)
        self.assertEqual(facts["commands"]["byteBufferAbortReset"],
                         [["AAA", "AA"], ["555", "55"], ["AAA", "F0"]])
        self.assertFalse(facts["erasePolicy"]["multipleSectorSelectionCommandsSupported"])
        self.assertTrue(facts["completionPolicy"]["consecutiveToggleReadsMustNotInterleaveOtherSectors"])
        self.assertFalse(facts["protection"]["passwordProtectionSupported"])
        self.assertEqual(facts["protection"]["uniformPpbGroups"], 38)
        self.assertEqual(facts["electrical"]["programEraseCurrentMaxMa"], 40)
        self.assertEqual(facts["electrical"]["standbyResetSleepCurrentMaxUa"], 20)
        self.assertEqual(record["historicalVersionFacts"]["programEraseCurrentMaxMa"], 30)
        self.assertTrue(facts["securedSilicon"]["unreadableIfSa0Suspended"])
        self.assertEqual(record["modelVariantFacts"]["EN29GL128H"]["wpLowProtectByteAddressRangeHex"],
                         ["FE0000", "FFFFFF"])
        self.assertIsNone(record["selectionSettings"]["organization"])
        self.assertGreaterEqual(len(record["verification"]["sourceConflicts"]), 7)
        self.assertFalse(record["verification"]["executorProfileConfigured"])

    def test_eon_f002_original_a_and_no_reset_variants_remain_distinct(self):
        for suffix, device, sectors in (
            ("B", "97", [16384, 8192, 8192, 32768, 65536, 65536, 65536]),
            ("T", "92", [65536, 65536, 65536, 32768, 8192, 8192, 16384]),
        ):
            with self.subTest(boot=suffix):
                model = f"EN29F002(A)(N){suffix}"
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=262144, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="7F1C7F" + device, mask="FFFFFFFF")])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertNotIn("profile", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["geometry"]["sectorBytesAscending"], sectors)
                self.assertEqual(sum(sectors), 262144)
                self.assertEqual(facts["identification"]["deviceReadOffsetsHex"], ["001", "101"])
                self.assertEqual(facts["identification"]["deviceValuesHex"], ["7F", device])
                self.assertFalse(facts["identification"]["catalogContainsPadding"])
                self.assertFalse(facts["erasePolicy"]["multipleSectorSelectionCommandsSupported"])
                self.assertTrue(facts["completionPolicy"]["recheckAfterDq5Required"])
                self.assertFalse(facts["operationTiming"]["eraseMaxIncludesInternalPreprogram"])
                variants = record["modelVariantFacts"]
                self.assertEqual(set(variants), {f"EN29F002{x}{suffix}" for x in ("", "N", "A", "AN")})
                for variant, value in variants.items():
                    no_reset = variant.endswith("N" + suffix)
                    self.assertEqual(value["hardwareResetSupported"], not no_reset)
                    self.assertEqual(value["temporarySectorUnprotectSupported"], not no_reset)
                    self.assertEqual(value["commandsAsPrinted"]["tableUnlockHex"], ["555", "AAA"])
                    self.assertEqual(value["commandsAsPrinted"]["flowUnlockHex"], ["5555", "2AAA"])
                    self.assertEqual(value["writeTimingBySpeed"]["90"]["dataSetupMinNs"], 45)
                    self.assertEqual(value["readTimingBySpeed"]["45"]["supplyMv"], [4750, 5250])
                self.assertIsNone(record["selectionSettings"]["modelVariant"])
                self.assertGreaterEqual(len(record["verification"]["sourceConflicts"]), 5)
                self.assertFalse(record["verification"]["executorProfileConfigured"])

    def test_pmc_firmware_byte_program_is_not_an_erase_block(self):
        for model, capacity, block_bytes, device in (
            ("Pm49FL002", 262144, 16384, "6D"),
            ("Pm49FL004", 524288, 65536, "6E"),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=1))
                self.assertEqual(chip["idMatch"], [dict(value="9D00" + device, mask="FFFFFF")])
                self.assertEqual(chip["clockHz"], 0)
                self.assertNotIn("profile", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["identification"]["device"], device)
                self.assertFalse(facts["identification"]["continuationAddressAcrossModesResolved"])
                self.assertEqual(facts["commands"]["chipEraseModes"], ["A/A Mux"])
                self.assertEqual(facts["commands"]["blockEraseFinal"]["dataHex"], "50")
                self.assertEqual(facts["commands"]["unlock"][1], dict(addressHex="2AAA", dataHex="55"))
                self.assertEqual(facts["eraseGeometry"]["blockBytes"], block_bytes)
                self.assertEqual(facts["eraseGeometry"]["sectorBytes"], 4096)
                self.assertEqual(facts["eraseGeometry"]["blockCount"] * block_bytes, capacity)
                self.assertEqual(facts["operationTiming"]["byteProgramMaxUs"], 40)
                self.assertEqual(facts["operationTiming"]["sectorEraseMaxMs"], 80)
                self.assertEqual(facts["protection"]["blockRegisterModes"], ["FWH"])
                self.assertEqual(facts["protection"]["tblProtectedTopBytes"], block_bytes)
                self.assertFalse(facts["interface"]["fwh"]["frameAbortTerminatesInternalWrite"])
                self.assertEqual(facts["reset"]["busyResetLatencyUs"], 10)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertIn("A/A Mux continuation-manufacturer address", record["remainingFields"])
                self.assertFalse(record["verification"]["executorProfileConfigured"])

    def test_pmc_firmware_revisions_and_lock_table_conflicts_remain_separate(self):
        for model in ("Pm49FL002", "Pm49FL004"):
            record = self.reviews[model]
            revisions = record["revisionDependentFacts"]
            self.assertEqual(revisions["older"]["temperatureC"]["max"], 70)
            self.assertEqual(revisions["newer"]["temperatureC"]["max"], 85)
            self.assertEqual(revisions["older"]["vsopPin1"], "VCC")
            self.assertEqual(revisions["newer"]["vsopPin1"], "NC")
            self.assertEqual(revisions["older"]["environmentalSuffixE"], "lead-free (Pb-free)")
            self.assertEqual(revisions["newer"]["environmentalSuffixE"], "halogen-free")
            self.assertIsNone(revisions["selectedManualRevision"])
        protection = self.reviews["Pm49FL002"]["protocolFacts"]["protection"]
        self.assertFalse(protection["blockRegisterAddressMapResolved"])
        self.assertEqual(len(protection["blockRegistersAsPrinted"]), 8)
        self.assertEqual(len(protection["blockRegistersAsPrinted"][1]["protectedRangesHex"]), 3)
        self.assertIn("Pm49FL002 block-lock register coverage", self.reviews["Pm49FL002"]["remainingFields"])
        protection = self.reviews["Pm49FL004"]["protocolFacts"]["protection"]
        self.assertTrue(protection["blockRegisterAddressMapResolved"])
        self.assertEqual(len(protection["blockRegisters"]), 8)
        self.assertEqual(protection["blockRegisters"][0]["addressHex"], "FFB80002")
        self.assertEqual(protection["blockRegisters"][-1]["protectedRangeHex"], ["70000", "7FFFF"])

    def test_integral_spi_eeprom_package_independent_fields(self):
        for model, capacity, address_bytes, address_bits in (
            ("IN25AA020", 256, 1, 8), ("IN25AA040", 512, 1, 9),
            ("IN25AA080", 1024, 2, 10), ("IN25AA160", 2048, 2, 11),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=16))
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertNotIn("profile", chip)
                self.assertEqual(record["status"], "reviewed")
                self.assertEqual(record["protocolFacts"]["writeCycleTestConditions"],
                                 dict(supplyMv=4500, clockHz=3_000_000))
                self.assertEqual(record["verifiedValues"]["memoryAddressing"]["value"],
                                 dict(addressBytes=address_bytes, significantAddressBits=address_bits,
                                      addressBitsInOpcode=1 if capacity == 512 else 0))
                self.assertEqual(record["verifiedValues"]["orderingSuffixes"]["value"],
                                 dict(N="DIP", D="SOIC"))

    def test_sanyo_variant_documents_do_not_resolve_unsuffixed_models(self):
        expected = {
            "LE25U20A": {"LE25U20AQG", "LE25U20AFD", "LE25U20AMB"},
            "LE25U40C": {"LE25U40CQE", "LE25U40CQH"},
            "LE25S20": {"LE25S20MB", "LE25S20FD", "LE25S20XA"},
            "LE25S40Q": {"LE25S40QE"},
            "LE25S81": {"LE25S81QE", "LE25S81A"},
        }
        for model, variants in expected.items():
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["status"], "pending")
                self.assertEqual(set(record["candidateModelFacts"]), variants)
                document_ids = [document["id"] for document in record["documents"]]
                self.assertEqual(len(document_ids), len(set(document_ids)))
                for document in record["documents"]:
                    self.assertTrue((ROOT / document["path"]).is_file())
                for candidate in variants:
                    facts = record["candidateModelFacts"][candidate]
                    self.assertEqual(facts["document"]["id"], candidate)
                    self.assertIn(facts["document"], record["documents"])
                    self.assertTrue(facts["sourcePages"])
                    for pages in facts["sourcePages"].values():
                        self.assertTrue(all(1 <= page <= facts["document"]["pageCount"] for page in pages))
                    facts = facts["facts"]
                    self.assertEqual(facts["geometry"]["pageBytes"], 256)
                    self.assertTrue(facts["jedecId9F"].startswith("62"))
        s81 = self.reviews["LE25S81"]["candidateModelFacts"]
        self.assertEqual(s81["LE25S81QE"]["facts"]["supplyVoltageMv"], [1650, 1950])
        self.assertEqual(s81["LE25S81QE"]["facts"]["maxPageProgramMs"], 0.5)
        self.assertEqual(s81["LE25S81QE"]["facts"]["clockHz"],
                         {"read03Hz": 33000000, "otherCommandsHz": 40000000})
        self.assertEqual(s81["LE25S81QE"]["facts"]["statusRegister1Bits"][6], "CMP")
        self.assertEqual(s81["LE25S81A"]["facts"]["clockHz"],
                         {"read03Hz": 40000000, "read0BHz": 70000000,
                          "dualReadHz": 66000000, "otherCommandsHz": 70000000})
        self.assertEqual(s81["LE25S81A"]["facts"]["statusRegister1Bits"][6], "SUS")
        self.assertEqual(s81["LE25S81A"]["sourcePages"]["clockHz"], [1, 8, 45])

        u40 = self.reviews["LE25U40C"]["documents"]
        mirror = next(document for document in u40 if document["id"] == "SANYO-LE25U40CQE-959444-PDF")
        onsemi = self.reviews["LE25U40C"]["candidateModelFacts"]["LE25U40CQE"]["document"]
        self.assertEqual(mirror["version"], "July 2013 (No. A2163)")
        self.assertEqual(mirror["pdfMetadataCreationDate"], "2016-01-16")
        self.assertEqual(onsemi["version"], "February 2017 - Rev. 1")

        mixed_sanyo = self.reviews["LE25FU406C/LE25U40CMC"]
        self.assertEqual(mixed_sanyo["status"], "fields-reviewed")
        self.assertIn("LE25FU406C exact-model identity and fields", mixed_sanyo["remainingFields"])
        self.assertEqual(mixed_sanyo["candidateModelFacts"]["LE25U40CMC"]["facts"]["clockHz"],
                         {"read03Hz": 25000000, "otherCommandsHz": 40000000})

        findings = json.loads((ROOT / "artifacts/datasheet-audit/sanyo/findings.json").read_text(encoding="utf-8"))
        audit_variants = {**expected, "LE25U20A": {"LE25U20AQG", "LE25U20AFD"}}
        for model, variants in audit_variants.items():
            self.assertEqual(set(findings[model]["candidateModelFacts"]), variants)
        self.assertNotIn("LE25F40", self.chips)
        self.assertNotIn("LE25F40", self.reviews)


    def test_generalplus_exact_manual_protocols_and_selection_settings(self):
        expected = {
            "GPR25L005E": (65536, "C22010", "05", 16, 40),
            "GPR25L020B": (262144, "C22012", "11", 64, 15),
            "GPR25L161B": (2097152, "C22015", "14", 512, 100),
        }
        for model, (capacity, jedec, signature, sectors, status_ms) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertTrue(record["remainingFields"])
                facts = record["protocolFacts"]
                self.assertEqual(facts["spiModes"], [0, 3])
                self.assertEqual(facts["addressBytes"], 3)
                self.assertEqual(facts["readId"], dict(opcode="9F", dummyBytes=0,
                                                     responseBytes=3, responseHex=jedec))
                self.assertEqual(facts["electronicSignature"],
                                 dict(opcode="AB", dummyBytes=3, responseBytes=1, responseHex=signature))
                self.assertEqual(facts["read"]["opcode"], "03")
                self.assertEqual(facts["fastRead"]["dummyBytes"], 1)
                self.assertEqual(facts["pageProgram"]["pageBytes"], 256)
                self.assertEqual(facts["pageProgram"]["maxDataBytes"], 256)
                self.assertEqual(facts["pageProgram"]["overflow"], "wrap within the same 256-byte page")
                self.assertEqual(facts["sectorErase"]["sectorBytes"], 4096)
                self.assertEqual(facts["sectorErase"]["sectorCount"], sectors)
                self.assertEqual(facts["timing"]["statusWriteMaxMs"], status_ms)
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(record["selectionSettings"]["clockHz"], chip["clockHz"])
                self.assertEqual(record["selectionSettings"]["supplyMv"], chip["voltageMv"]["selected"])
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
                self.assertNotIn("profile", chip)

    def test_generalplus_161b_four_block_protection_bits_and_security_commands(self):
        chip, record = self.chips["GPR25L161B"], self.reviews["GPR25L161B"]
        register = chip["statusRegisters"]["registers"][0]
        self.assertEqual(register["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "CP", "SRWD"])
        self.assertEqual((register["editableMask"], register["readOnlyMask"], register["oneTimeMask"]),
                         ("3C", "C3", "00"))
        facts = record["protocolFacts"]
        self.assertEqual(facts["statusWrite"]["deviceWritableMask"], "BC")
        self.assertEqual(facts["protection"]["bpMask"], "3C")
        self.assertEqual(len(facts["protection"]["rangesByCode"]), 16)
        self.assertEqual(facts["protection"]["rangesByCode"][10]["protectedBlocks"], list(range(16)))
        self.assertEqual(facts["protection"]["rangesByCode"][14]["protectedBlocks"], list(range(31)))
        self.assertEqual(facts["dualRead"], dict(opcode="BB", commandLines=1, addressLines=2,
                                               dataLines=2, addressBits=24, dummyBits=8,
                                               maxClockHz=50000000, pages=[8, 9, 15, 23]))
        self.assertEqual(facts["continuousProgram"]["initialDataBytes"], 2)
        self.assertFalse(facts["continuousProgram"]["wraps"])
        security = facts["security"]
        self.assertEqual((security["otpBytes"], security["customerOffset"], security["customerBytes"]),
                         (64, 16, 48))
        self.assertEqual(security["lockCommand"], dict(opcode="2F", dataBytes=0,
                                                     writeEnableRequired=False, permanent=True))
        self.assertEqual(chip["statusRegisters"]["writeCommands"], [dict(command="01", registers=[0])])
        self.assertIn("RDPR A1 omitted from command table", record["remainingFields"])

    def test_generalplus_document_conditions_and_discrepancies(self):
        small = self.reviews["GPR25L005E"]
        self.assertEqual(small["protocolFacts"]["blockErase"]["opcodes"], ["52", "D8"])
        self.assertEqual(small["protocolFacts"]["dualRead"]["dummyClocks"], 8)
        self.assertIn("GPR25L005B-HS01x ordering identity", small["remainingFields"])
        medium = self.reviews["GPR25L020B"]
        self.assertEqual(medium["protocolFacts"]["statusWrite"]["deviceWritableMask"], "8C")
        self.assertEqual(medium["protocolFacts"]["timing"]["clockLimits"]["other15PfPrintedMHz"], [70, 85])
        self.assertIn("70/85 MHz speed-grade conditions", medium["remainingFields"])
        self.assertEqual(medium["protocolFacts"]["statusWrite"]["enduranceTiming"]["baseMs"], 15)
        self.assertEqual(medium["protocolFacts"]["timing"]["performanceMaxConditions"],
                         dict(temperatureC=70, supplyMv=3000))
        large = self.reviews["GPR25L161B"]
        self.assertEqual(large["protocolFacts"]["timing"]["clockLimits"]["minClockHz"], 10000)
        self.assertEqual(large["protocolFacts"]["acceleration"]["supplyMv"], dict(min=11000, max=11500))
        self.assertIn("ACC input-voltage exception", large["remainingFields"])
        self.assertTrue(all(record["verification"]["sourceConflicts"] for record in (small, medium, large)))


    def test_excelsemi_three_block_protection_bits_and_independent_parameter_page(self):
        expected = {
            "ES25P40": (524288, "4A2013", "12", 8),
            "ES25P80": (1048576, "4A2014", "13", 16),
            "ES25P16": (2097152, "4A2015", "14", 32),
        }
        for model, (capacity, jedec, signature, sectors) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                register = chip["statusRegisters"]["registers"][0]
                self.assertEqual((register["editableMask"], register["readOnlyMask"]), ("1C", "E3"))
                self.assertEqual(register["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "", "", "SRWD"])
                facts = record["protocolFacts"]
                self.assertEqual(facts["readId"]["responseHex"], jedec)
                self.assertEqual(facts["electronicSignature"]["responseHex"], signature)
                self.assertEqual(facts["readManufacturerDevice"]["dummyBytes"], 3)
                self.assertEqual(facts["readManufacturerDevice"]["responseHex"], "4A" + signature)
                self.assertEqual(facts["sectorErase"], dict(opcode="D8", addressBytes=3,
                                                          sectorBytes=65536, sectorCount=sectors,
                                                          writeEnableRequired=True, pages=[8, 10, 19]))
                self.assertEqual(facts["bulkErase"]["opcode"], "C7")
                self.assertEqual(facts["statusWrite"]["deviceWritableMask"], "9C")
                self.assertEqual(facts["parameterPage"]["capacityBytes"], 256)
                self.assertEqual(facts["parameterPage"]["readOpcode"], "53")
                self.assertEqual(facts["parameterPage"]["fastReadOpcode"], "5B")
                self.assertEqual(facts["parameterPage"]["programOpcode"], "52")
                self.assertEqual(facts["parameterPage"]["eraseOpcode"], "D5")
                self.assertEqual(facts["parameterPage"]["significantAddressBits"], 8)
                self.assertEqual(facts["timing"]["read03MaxHz"], 40000000)
                self.assertEqual(facts["timing"]["otherMaxHz"], 75000000)
                self.assertEqual(facts["timing"]["powerUpDelayMinMs"], 10)
                self.assertEqual(facts["timing"]["statusWriteMaxMs"], 5)
                self.assertEqual(facts["timing"]["pageProgramMaxMs"], 3)
                self.assertEqual(facts["timing"]["sectorEraseMaxMs"], 3000)
                self.assertEqual(facts["timing"]["parameterEraseMaxMs"], 100)
                self.assertNotIn("profile", chip)
                self.assertEqual(record["selectionSettings"], dict(clockHz=468750, supplyMv=0,
                                                                 idMatch=chip["idMatch"]))

    def test_excelsemi_document_specific_bulk_erase_and_ordering(self):
        small = self.reviews["ES25P40"]
        self.assertEqual(small["protocolFacts"]["timing"]["bulkEraseMaxMs"], 12000)
        self.assertEqual(small["protocolFacts"]["timing"]["bulkEraseTypicalMs"], 6000)
        self.assertEqual(small["documentDiscrepancies"][0]["featureTypicalMs"], 3000)
        self.assertEqual(self.reviews["ES25P80"]["protocolFacts"]["timing"]["bulkEraseMaxMs"], 12000)
        self.assertEqual(self.reviews["ES25P16"]["protocolFacts"]["timing"]["bulkEraseMaxMs"], 24000)
        for model in ("ES25P40", "ES25P80", "ES25P16"):
            record = self.reviews[model]
            self.assertEqual(record["orderingInformation"]["definedPackageTypes"], [2])
            self.assertEqual(record["orderingInformation"]["validCombinationPackageTypes"], [2, 7])
            self.assertTrue(record["orderingInformation"]["revisionRemovesWson"])
            self.assertTrue(record["remainingFields"])
            self.assertEqual(record["protocolFacts"]["timing"]["maximumConditions"],
                             dict(temperatureC=90, supplyMv=2700, cycles=100000))
            self.assertEqual(record["protocolFacts"]["timing"]["typicalConditions"],
                             dict(temperatureC=25, supplyMv=3000, cycles=10000, pattern="checkerboard"))


    def test_khic_exact_density_protocols_and_protection_bits(self):
        expected = {
            "KH25L512": (65536, "C22010", "05", "0C", ["52", "D8"], 2000),
            "KH25L1005": (131072, "C22011", "10", "0C", ["D8"], 2000),
            "KH25L2005": (262144, "C22012", "11", "0C", ["D8"], 3800),
            "KH25L4005A": (524288, "C22013", "12", "1C", ["52", "D8"], 7500),
            "KH25L8005": (1048576, "C22014", "13", "1C", ["52", "D8"], 15000),
        }
        for model, (capacity, jedec, signature, bp_mask, block_opcodes, erase_ms) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["manufacturer"], "KHIC")
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                register = chip["statusRegisters"]["registers"][0]
                self.assertEqual(register["editableMask"], bp_mask)
                self.assertEqual(int(register["readOnlyMask"], 16), 255 ^ int(bp_mask, 16))
                facts = record["protocolFacts"]
                self.assertEqual(facts["readId"]["responseHex"], jedec)
                self.assertEqual(facts["electronicSignature"]["responseHex"], signature)
                self.assertEqual(facts["manufacturerDeviceId"]["address00ResponseHex"], "C2" + signature)
                self.assertEqual(facts["manufacturerDeviceId"]["address01ResponseHex"], signature + "C2")
                self.assertEqual(facts["manufacturerDeviceId"]["dummyBytes"], 2)
                self.assertEqual(facts["manufacturerDeviceId"]["addressBytes"], 1)
                self.assertEqual(facts["blockErase"]["opcodes"], block_opcodes)
                self.assertEqual(facts["blockErase"]["blockBytes"], 65536)
                self.assertEqual(facts["sectorErase"]["opcode"], "20")
                self.assertEqual(facts["sectorErase"]["sectorBytes"], 4096)
                self.assertEqual(facts["sectorErase"]["sectorCount"], capacity // 4096)
                self.assertEqual(facts["timing"]["chipEraseMaxMs"], erase_ms)
                self.assertEqual(facts["timing"]["read03MaxHz"], 25000000)
                self.assertEqual(facts["timing"]["otherMaxHz"], 66000000)
                self.assertEqual(facts["timing"]["pageProgramMaxMs"], 5)
                self.assertEqual(facts["timing"]["sectorEraseMaxMs"], 120)
                self.assertEqual(facts["statusWrite"]["enduranceTiming"]["exampleAt20000CyclesMs"], 30)
                self.assertEqual(record["verification"]["hostStatusWriteTimeoutMs"], 1000)
                self.assertEqual(record["selectionSettings"], dict(supplyMv=0, clockHz=468750,
                                                                 idMatch=chip["idMatch"]))
                self.assertNotIn("profile", chip)
                self.assertTrue(record["remainingFields"])


    def test_fudan_fm25q32_security_and_document_specific_reset_limits(self):
        chip, record = self.chips["FM25Q32"], self.reviews["FM25Q32"]
        facts = record["protocolFacts"]
        self.assertEqual(facts["readId"]["responseHex"], "A14016")
        self.assertEqual(facts["security"]["sectorBytes"], 256)
        self.assertEqual(facts["security"]["sectorCount"], 4)
        self.assertEqual(facts["security"]["addressBases"], [0, 4096, 8192, 12288])
        self.assertEqual(facts["security"]["lockMask"], "3C")
        self.assertEqual(facts["security"]["readDummyBytes"], 1)
        self.assertEqual(facts["timing"]["pageProgramMaxMs"], 5)
        self.assertEqual(facts["timing"]["sectorEraseMaxMs"], 300)
        self.assertEqual(facts["timing"]["block32EraseMaxMs"], 1800)
        self.assertEqual(facts["timing"]["block64EraseMaxMs"], 2000)
        self.assertEqual(facts["timing"]["chipEraseMaxMs"], 128000)
        self.assertEqual(facts["timing"]["acResetMaxUs"], 20)
        self.assertEqual(facts["reset"]["proseApproximateUs"], 30)
        self.assertEqual(facts["qpi"]["dummyOptions"], [
            dict(code=0, clocks=2, maxHz=50000000), dict(code=1, clocks=4, maxHz=80000000),
            dict(code=2, clocks=6, maxHz=104000000), dict(code=3, clocks=8, maxHz=104000000)])
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertIn("reset duration", record["remainingFields"])
        self.assertIn("security sector zero omission", record["remainingFields"])
        self.assertIn("CMP block labels", record["remainingFields"])
        self.assertEqual(chip["statusRegisters"]["protocol"], "datasheet-only")
        self.assertFalse(chip["statusRegisters"]["writeCommands"])
        self.assertNotIn("profile", chip)


    def test_pct25vf032b_byte_program_is_not_a_256_byte_page_program(self):
        chip, record = self.chips["PCT25VF032B"], self.reviews["PCT25VF032B"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=4194304, pageBytes=1))
        facts = record["protocolFacts"]
        self.assertEqual(facts["byteProgram"]["opcode"], "02")
        self.assertEqual(facts["byteProgram"]["dataBytes"], 1)
        self.assertEqual(facts["aaiProgram"]["opcode"], "AD")
        self.assertEqual(facts["aaiProgram"]["initialDataBytes"], 2)
        self.assertEqual(facts["aaiProgram"]["continuationAddressBytes"], 0)
        self.assertEqual(facts["aaiProgram"]["terminateOpcode"], "04")
        self.assertFalse(facts["aaiProgram"]["wraps"])
        self.assertEqual(facts["readId"]["responseHex"], "BF254A")
        self.assertEqual(facts["manufacturerDeviceId"]["opcodes"], ["90", "AB"])
        self.assertEqual(facts["manufacturerDeviceId"]["address00ResponseHex"], "BF4A")
        self.assertEqual(facts["timing"]["byteProgramMaxUs"], 10)
        self.assertEqual(facts["timing"]["aaiWordProgramMaxUs"], 10)
        self.assertEqual(facts["timing"]["sectorEraseMaxMs"], 25)
        self.assertEqual(facts["timing"]["blockEraseMaxMs"], 25)
        self.assertEqual(facts["timing"]["chipEraseMaxMs"], 50)
        self.assertEqual(facts["powerOn"]["statusHex"], "1C")
        register = chip["statusRegisters"]["registers"][0]
        self.assertEqual((register["editableMask"], register["readOnlyMask"]), ("1C", "E3"))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertIn("BP3 reserved/writeable descriptions", record["remainingFields"])
        self.assertIn("status-write maximum duration", record["remainingFields"])
        self.assertNotIn("profile", chip)


    def test_spansion_small_k_exact_model_protocol_and_status_permissions(self):
        expected = {
            "S25FL004K": (524288, "EF4013", "12", 19, 22),
            "S25FL008K": (1048576, "EF4014", "13", 20, 22),
            "S25FL016K": (2097152, "EF4015", "14", 21, 23),
            "S25FL032K": (4194304, "EF4016", "15", 16, 17),
        }
        for model, (capacity, jedec, signature, cmp0, cmp1) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=jedec, mask="FFFFFF")])
                first, second = chip["statusRegisters"]["registers"]
                self.assertEqual((first["editableMask"], first["readOnlyMask"]), ("1C", "E3"))
                self.assertEqual((second["editableMask"], second["readOnlyMask"]), ("00", "FF"))
                self.assertEqual(chip["statusRegisters"]["writeCommands"],
                                 [dict(command="01", registers=[0, 1])])
                facts = record["protocolFacts"]
                self.assertEqual(facts["spiModes"], [0, 3])
                self.assertEqual(facts["readId"]["responseHex"], jedec)
                self.assertEqual(facts["electronicSignature"]["responseHex"], signature)
                self.assertEqual(facts["read"]["addressBytes"], 3)
                self.assertEqual(facts["fastRead"]["dummyBytes"], 1)
                self.assertEqual(facts["pageProgram"]["wrapBoundaryBytes"], 256)
                self.assertEqual(facts["quadPageProgram"]["opcode"], "32")
                self.assertEqual([(e["opcode"], e["sizeBytes"]) for e in facts["erase"]],
                                 [("20", 4096), ("52", 32768), ("D8", 65536)])
                self.assertEqual(facts["chipErase"]["opcodes"], ["C7", "60"])
                self.assertEqual(facts["protection"]["pages"], [cmp0, cmp1])
                self.assertEqual(facts["security"]["addressBases"], [4096, 8192, 12288])
                self.assertEqual(facts["security"]["readWrapBoundaryBytes"], 256)
                self.assertEqual(facts["security"]["otpLockMask"], "38")
                self.assertEqual(facts["sfdp"]["opcode"], "5A")
                self.assertEqual(facts["uniqueId"]["dummyBytes"], 4)
                self.assertEqual(facts["uniqueId"]["responseBytes"], 8)
                self.assertEqual(facts["suspendResume"]["suspendMaxUs"], 20)
                self.assertFalse(facts["suspendResume"]["chipEraseSuspendSupported"])
                self.assertEqual(facts["timing"]["writeStatusMaxMs"], 15)
                self.assertEqual(facts["timing"]["pageProgramMaxMs"], 3)
                self.assertEqual(facts["timing"]["sectorEraseMaxMsAfter50000Cycles"], 400)
                self.assertEqual(facts["timing"]["block32EraseMaxMs"], 800)
                self.assertEqual(facts["timing"]["block64EraseMaxMs"], 1000)
                self.assertEqual(facts["hostStatusEditor"]["writeTimeoutMs"], 1000)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertTrue(record["documentDiscrepancies"])
                self.assertNotIn("profile", chip)
        self.assertEqual(self.reviews["S25FL032K"]["protocolFacts"]["timing"]["chipEraseMaxMs"], 15000)
        for model in ("S25FL004K", "S25FL008K", "S25FL016K"):
            self.assertIsNone(self.reviews[model]["protocolFacts"]["timing"]["chipEraseMaxMs"])
        self.assertIn("low-voltage fast clock limit", self.reviews["S25FL016K"]["remainingFields"])

    def test_spansion_a_exact_model_protocol_and_status_permissions(self):
        # Independent values from each exact-model manual's command and AC tables.
        expected = {
            "S25FL004A": (524288, "010212", "12", 65, 24000, ["A Amendment 1"], 34),
            "S25FL008A": (1048576, "010213", "13", 150, 48000, ["B0"], 27),
            "S25FL016A": (2097152, "010214", "14", 150, 96000, ["C Amendment 4"], 29),
            "S25FL032A": (4194304, "010215", "15", 150, 192000, ["C0"], 32),
            "S25FL064A": (8388608, "010216", "16", 150, 384000, ["C Amendment 4"], 31),
        }
        protected_bytes = {
            "S25FL004A": [0, 65536, 131072, 262144, 524288, 524288, 524288, 524288],
            "S25FL008A": [0, 65536, 131072, 262144, 524288, 1048576, 1048576, 1048576],
            "S25FL016A": [0, 65536, 131072, 262144, 524288, 1048576, 2097152, 2097152],
            "S25FL032A": [0, 65536, 131072, 262144, 524288, 1048576, 2097152, 4194304],
            "S25FL064A": [0, 131072, 262144, 524288, 1048576, 2097152, 4194304, 8388608],
        }
        for model, (capacity, jedec, signature, status_ms, erase_ms, version, ac_page) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=jedec, mask="FFFFFF")])
                self.assertEqual((chip["voltageMv"]["selected"], chip["clockHz"]), (0, 468750))
                register, = chip["statusRegisters"]["registers"]
                self.assertEqual(register["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "", "", "SRWD"])
                self.assertEqual((register["editableMask"], register["readOnlyMask"]), ("1C", "E3"))
                self.assertEqual(register["oneTimeMask"], "00")
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [dict(command="01", registers=[0])])
                facts = record["protocolFacts"]
                self.assertEqual(facts["spiModes"], [0, 3])
                self.assertEqual(facts["readId"]["responseHex"], jedec)
                self.assertEqual(facts["readId"]["dummyBytes"], 0)
                self.assertEqual(facts["electronicSignature"]["responseHex"], signature)
                self.assertEqual(facts["electronicSignature"]["dummyBytes"], 3)
                self.assertEqual((facts["read"]["opcode"], facts["read"]["addressBytes"],
                                  facts["read"]["dummyBytes"]), ("03", 3, 0))
                self.assertEqual((facts["fastRead"]["opcode"], facts["fastRead"]["dummyBytes"]), ("0B", 1))
                self.assertEqual(facts["read"]["wrapAddress"], 0)
                self.assertEqual((facts["pageProgram"]["opcode"], facts["pageProgram"]["dataBytesMax"],
                                  facts["pageProgram"]["wrapBoundaryBytes"]), ("02", 256, 256))
                self.assertEqual([(e["opcode"], e["sizeBytes"]) for e in facts["erase"]], [("D8", 65536)])
                self.assertEqual(facts["chipErase"]["opcodes"], ["C7"])
                self.assertEqual(facts["protection"]["protectedBytesByBpCode"], protected_bytes[model])
                self.assertEqual(facts["statusWrite"]["deviceWritableMask"], "9C")
                self.assertEqual(facts["statusWrite"]["editorEditableMask"], "1C")
                self.assertEqual(facts["statusWrite"]["editorPreservedMask"], "E3")
                self.assertEqual(facts["statusWrite"]["dataBytes"], 1)
                self.assertEqual(facts["timing"]["writeStatusMaxMs"], status_ms)
                self.assertEqual(facts["timing"]["pageProgramMaxMs"], 3)
                self.assertEqual(facts["timing"]["sectorEraseMaxMs"], 3000)
                self.assertEqual(facts["timing"]["chipEraseMaxMs"], erase_ms)
                self.assertEqual(facts["timing"]["clockHighLowMinNs"], 9)
                self.assertEqual(facts["timing"]["pages"], [ac_page])
                self.assertEqual(facts["hostStatusEditor"]["writeTimeoutMs"], 1000)
                self.assertGreaterEqual(facts["hostStatusEditor"]["writeTimeoutMs"], status_ms)
                self.assertEqual(facts["powerDown"]["enterMaxUs"], 3)
                self.assertEqual(facts["powerDown"]["releaseMaxUs"], 30)
                self.assertEqual(facts["powerOn"]["factoryStatusHex"], "00")
                document = next(d for d in record["documents"] if d["path"] == facts["document"])
                self.assertEqual(document["version"], version)
                self.assertNotIn("profile", chip)
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
        for model in ("S25FL004A", "S25FL008A"):
            self.assertEqual(self.reviews[model]["status"], "reviewed")
            self.assertEqual(self.reviews[model]["remainingFields"], [])
        for model in ("S25FL016A", "S25FL032A", "S25FL064A"):
            self.assertEqual(self.reviews[model]["status"], "fields-reviewed")
            self.assertIn("protection-size summary", self.reviews[model]["remainingFields"])
        self.assertIn("packing-code availability", self.reviews["S25FL032A"]["remainingFields"])
        self.assertIn("READ maximum clock", self.reviews["S25FL064A"]["remainingFields"])
        self.assertIn("ordering package N", self.reviews["S25FL064A"]["remainingFields"])
        self.assertEqual(self.reviews["S25FL064A"]["protocolFacts"]["document"],
                         "datasheets/spansion/S25FL064A-C4.pdf")
        self.assertEqual(self.reviews["S25FL016A"]["protocolFacts"]["timing"]["pageProgramTypicalMs"], 1.4)

    def test_spansion_p_exact_model_protocol_and_status_permissions(self):
        expected = {
            "S25FL032P": (4194304, "010215", 50, 64000, ["*L"], ["09"], 49),
            "S25FL064P": (8388608, "010216", 100, 128000, ["*J"], ["08"], 53),
        }
        for model, (capacity, jedec, status_ms, erase_ms, version, earlier, ac_page) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=jedec, mask="FFFFFF")])
                sr, cr = chip["statusRegisters"]["registers"]
                self.assertEqual(sr["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "E_ERR", "P_ERR", "SRWD"])
                self.assertEqual((sr["editableMask"], sr["readOnlyMask"]), ("1C", "E3"))
                self.assertEqual((cr["editableMask"], cr["readOnlyMask"]), ("00", "FF"))
                self.assertEqual(cr["bits"],
                                 ["FREEZE", "QUAD", "TBPARM(OTP)", "BPNV(OTP)", "", "TBPROT(OTP)", "", ""])
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [dict(command="01", registers=[0, 1])])
                self.assertNotIn("profile", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["spiModes"], [0, 3])
                self.assertEqual(facts["readId"]["responseHex"], jedec)
                self.assertFalse(facts["readIdExtension"]["completeResponseLengthVerified"])
                self.assertEqual(facts["readIdExtension"]["tableLengthByteHex"], "4D")
                self.assertEqual((facts["read"]["opcode"], facts["read"]["dummyBytes"],
                                  facts["read"]["maxClockHz"]), ("03", 0, 40000000))
                self.assertEqual((facts["fastRead"]["opcode"], facts["fastRead"]["dummyBytes"],
                                  facts["fastRead"]["maxClockHz"]), ("0B", 1, 104000000))
                self.assertEqual((facts["dualIoRead"]["opcode"], facts["dualIoRead"]["modeBits"],
                                  facts["dualIoRead"]["dummyClocks"]), ("BB", 8, 0))
                self.assertEqual((facts["quadIoRead"]["opcode"], facts["quadIoRead"]["modeBits"],
                                  facts["quadIoRead"]["dummyClocks"]), ("EB", 8, 4))
                self.assertEqual((facts["pageProgram"]["dataBytesMax"], facts["pageProgram"]["wrapBoundaryBytes"]),
                                 (256, 256))
                self.assertEqual(facts["quadPageProgram"]["opcode"], "32")
                self.assertEqual([(e["opcode"], e["sizeBytes"]) for e in facts["erase"]],
                                 [("20", 4096), ("40", 8192), ("D8", 65536)])
                self.assertTrue(all(e["parameterRegionOnly"] for e in facts["erase"][:2]))
                self.assertEqual(facts["chipErase"]["opcodes"], ["60", "C7"])
                self.assertEqual((facts["statusWrite"]["srDeviceWritableMask"],
                                  facts["statusWrite"]["srEditorEditableMask"],
                                  facts["statusWrite"]["crEditorPreservedMask"]), ("9C", "1C", "FF"))
                self.assertEqual(facts["statusWrite"]["supportedDataBytes"], [1, 2])
                self.assertEqual(facts["hostStatusEditor"]["dataBytes"], 2)
                self.assertEqual(facts["hostStatusEditor"]["writeTimeoutMs"], 1000)
                self.assertGreaterEqual(facts["hostStatusEditor"]["writeTimeoutMs"], status_ms)
                self.assertEqual(facts["configuration"]["permanentZeroToOneMask"], "2C")
                self.assertEqual(facts["timing"]["writeStatusMaxMs"], status_ms)
                self.assertEqual(facts["timing"]["pageProgramMaxMs"], 3)
                self.assertEqual(facts["timing"]["sectorEraseMaxMs"], 2000)
                self.assertEqual(facts["timing"]["parameterEraseMaxMs"], 800)
                self.assertEqual(facts["timing"]["chipEraseMaxMs"], erase_ms)
                self.assertIn(ac_page, facts["timing"]["pages"])
                self.assertEqual(facts["powerOn"]["operationWaitUs"], 300)
                self.assertEqual((facts["powerDown"]["enterMaxUs"], facts["powerDown"]["releaseMaxUs"]), (10, 30))
                otp = facts["otp"]
                self.assertEqual((otp["programOpcode"], otp["programDataBytes"], otp["readOpcode"],
                                  otp["readDummyBytes"], otp["dataBytes"]), ("42", 1, "4B", 1, 506))
                self.assertEqual([b["address"] for b in otp["lockBytes"]],
                                 ["0100", "0112", "0113", "0214", "0215"])
                self.assertEqual(otp["ranges"]["otp31"], ["02F6", "02FF"])
                self.assertEqual(record["documents"][0]["version"], version)
                self.assertEqual(record["documents"][1]["version"], earlier)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertIn("RDID extended response length", record["remainingFields"])
                self.assertIn("AC clock-period inequality", record["remainingFields"])
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
        partial = self.reviews["S25FL032P"]
        self.assertFalse(partial["protocolFacts"]["otp"]["lockBitValueVerified"])
        self.assertNotIn("lockBitValue", partial["protocolFacts"]["otp"])
        self.assertFalse(partial["protocolFacts"]["erase"][1]["sectorPairVerified"])
        self.assertFalse(partial["protocolFacts"]["erase"][2]["protectedSectorRuleVerified"])
        self.assertIn("OTP locking polarity and initial ESN data", partial["remainingFields"])
        self.assertEqual(partial["orderingInformation"]["modelNumbers"], ["00", "01", "02", "03"])
        checked = self.reviews["S25FL064P"]["protocolFacts"]
        self.assertEqual(checked["otp"]["lockBitValue"], 0)
        self.assertEqual(checked["otp"]["standardEsnDataHex"], "FF")
        self.assertEqual(checked["erase"][1]["ignoredAddressBit"], 12)
        self.assertEqual(checked["configuration"]["mustConfigureBeforeFirstMainArrayProgramErase"],
                         ["TBPARM", "TBPROT"])
        self.assertEqual(self.reviews["S25FL064P"]["orderingInformation"]["modelNumbers"], ["00", "02", "03"])

    def test_spansion_d_exact_model_protocol_and_unresolved_identification(self):
        expected = {
            "S25FL001D": (131072, 32768, "0C", "F3", "8C", 10, 400, 1600, 30),
            "S25FL002D": (262144, 65536, "0C", "F3", "8C", 10, 800, 3200, 30),
            "S25FL004D": (524288, 65536, "1C", "E3", "9C", 2, 800, 7000, 31),
        }
        for model, (capacity, sector, editable, preserved, writable, program_ms, sector_ms, chip_ms, ac) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                sr, = chip["statusRegisters"]["registers"]
                self.assertEqual((sr["editableMask"], sr["readOnlyMask"]), (editable, preserved))
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [dict(command="01", registers=[0])])
                self.assertNotIn("profile", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["spiModes"], [0, 3])
                self.assertEqual(facts["documentedIdentificationOpcodes"], ["AB"])
                self.assertEqual((facts["electronicSignature"]["opcode"],
                                  facts["electronicSignature"]["dummyBytes"],
                                  facts["electronicSignature"]["responseBytes"]), ("AB", 3, 1))
                self.assertFalse(facts["catalogIdentification"]["verified"])
                self.assertEqual(facts["catalogIdentification"]["hostReadOpcode"], "9F")
                self.assertNotIn("idMatch.value", record["verifiedValues"])
                self.assertFalse(facts["hostStatusEditor"]["identificationCompatibleVerified"])
                self.assertEqual(facts["hostStatusEditor"]["writeTimeoutMs"], 1000)
                self.assertEqual(facts["statusWrite"]["deviceWritableMask"], writable)
                self.assertEqual(facts["statusWrite"]["editorEditableMask"], editable)
                self.assertEqual((facts["read"]["opcode"], facts["read"]["addressBytes"],
                                  facts["read"]["dummyBytes"]), ("03", 3, 0))
                self.assertEqual((facts["fastRead"]["opcode"], facts["fastRead"]["dummyBytes"]), ("0B", 1))
                self.assertEqual(facts["pageProgram"]["dataBytesMax"], 256)
                self.assertEqual([(e["opcode"], e["sizeBytes"]) for e in facts["erase"]], [("D8", sector)])
                self.assertEqual(facts["chipErase"]["opcodes"], ["C7"])
                self.assertEqual(facts["timing"]["pageProgramMaxMs"], program_ms)
                self.assertEqual(facts["timing"]["sectorEraseMaxMs"], sector_ms)
                self.assertEqual(facts["timing"]["chipEraseMaxMs"], chip_ms)
                self.assertEqual(facts["timing"]["pages"], [ac])
                self.assertEqual(facts["powerOn"]["operationWaitMinMs"], 2)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertIn("Catalog three-byte identification and host ID transaction", record["remainingFields"])
        one = self.reviews["S25FL001D"]
        self.assertEqual(one["protocolFacts"]["timing"]["writeStatusMaxMs"], 15)
        self.assertEqual(one["protocolFacts"]["statusLayoutReferences"]["fixedZeroBits"], [4, 5, 6])
        self.assertNotIn("responseHex", one["protocolFacts"]["electronicSignature"])
        self.assertFalse(one["protocolFacts"]["electronicSignature"]["responseHexVerified"])
        self.assertEqual(one["protocolFacts"]["powerMode"]["name"], "Software Protect")
        self.assertEqual(one["protocolFacts"]["powerMode"]["releaseMaxUs"], 1)
        self.assertIn("Electronic signature model mapping", one["remainingFields"])
        self.assertNotIn("Status-register drawing", one["remainingFields"])
        two = self.reviews["S25FL002D"]
        self.assertEqual(two["protocolFacts"]["protection"]["protectedBytesByBpCode"],
                         [0, 65536, 131072, 262144])
        self.assertEqual(two["protocolFacts"]["timing"]["writeStatusMaxMs"], 15)
        self.assertNotIn("responseHex", two["protocolFacts"]["electronicSignature"])
        self.assertNotIn("READ unused address bit A17", two["remainingFields"])
        self.assertEqual(two["orderingInformation"]["modelNumbers"], ["00", "01"])
        self.assertEqual(two["verification"]["modelSpecificTables"]["pages"], [1, 6, 10, 12, 30])
        four = self.reviews["S25FL004D"]
        self.assertEqual(four["protocolFacts"]["electronicSignature"]["responseHex"], "12")
        self.assertEqual(four["protocolFacts"]["timing"]["writeStatusAsPrinted"], dict(maximum=20, unit="ns"))
        self.assertFalse(four["protocolFacts"]["timing"]["writeStatusNormalizedMaxVerified"])
        self.assertNotIn("writeStatusMaxMs", four["protocolFacts"]["timing"])
        self.assertFalse(four["protocolFacts"]["powerOn"]["reinitializationLowVoltageAndDurationVerified"])
        self.assertIn("WRSR cycle-time unit", four["remainingFields"])
        self.assertIn("Power-down reinitialization limits", four["remainingFields"])
        self.assertEqual(four["documents"][1]["path"], "datasheets/spansion/S25FL004D-dzsc.pdf")

    def test_spansion_204k_208k_exact_status_commands_and_cycle_conditions(self):
        expected = {
            "S25FL204K": (524288, "014013", "12", 85000000, "0T", 2048, 8, 128, 3500, 7000, 8400),
            "S25FL208K": (1048576, "014014", "13", 76000000, "0R", 4096, 16, 256, 7000, 15000, 18000),
        }
        for model, (capacity, jedec, signature, clock, speed_code, pages, blocks, sectors,
                    chip_typical, chip_low, chip_high) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=jedec, mask="FFFFFF")])
                self.assertEqual(chip["voltageMv"]["selected"], 2700)
                self.assertEqual(chip["clockHz"], 468750)
                self.assertNotIn("profile", chip)
                sr, = chip["statusRegisters"]["registers"]
                self.assertEqual(sr["bits"], ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "", "SRP"])
                self.assertEqual((sr["readCommand"], sr["editableMask"], sr["readOnlyMask"], sr["oneTimeMask"]),
                                 ("05", "3C", "C3", "00"))
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [dict(command="01", registers=[0])])
                facts = record["protocolFacts"]
                self.assertTrue(facts["selectionOnly"])
                self.assertEqual(facts["spiModes"], [0, 3])
                self.assertEqual(facts["addressBytes"], 3)
                self.assertEqual((facts["readId"]["opcode"], facts["readId"]["dummyBytes"],
                                  facts["readId"]["responseBytes"], facts["readId"]["responseHex"]),
                                 ("9F", 0, 3, jedec))
                self.assertEqual(facts["read90"]["addressZeroResponseHex"], "01" + signature)
                self.assertEqual(facts["read90"]["addressOneResponseHex"], signature + "01")
                self.assertEqual((facts["electronicSignature"]["opcode"],
                                  facts["electronicSignature"]["dummyBytes"],
                                  facts["electronicSignature"]["responseHex"]), ("AB", 3, signature))
                self.assertEqual((facts["read"]["opcode"], facts["read"]["maxClockHz"]), ("03", 44000000))
                self.assertEqual((facts["fastRead"]["opcode"], facts["fastRead"]["dummyBytes"],
                                  facts["fastRead"]["maxClockHz"]), ("0B", 1, clock))
                self.assertEqual((facts["dualRead"]["opcode"], facts["dualRead"]["dummyBytes"],
                                  facts["dualRead"]["dataLines"]), ("3B", 1, 2))
                self.assertEqual(facts["statusWrite"]["deviceWritableMask"], "BC")
                self.assertEqual(facts["statusWrite"]["editorEditableMask"], "3C")
                self.assertEqual(facts["statusWrite"]["editorPreservedMask"], "C3")
                self.assertEqual(facts["pageProgram"]["wrapBoundaryBytes"], 256)
                self.assertEqual([(e["opcode"], e["sizeBytes"]) for e in facts["erase"]],
                                 [("20", 4096), ("D8", 65536)])
                self.assertEqual(facts["chipErase"]["opcodes"], ["C7", "60"])
                self.assertTrue(facts["chipErase"]["requiresBpZero"])
                self.assertEqual(facts["protection"]["noProtectionCodes"], ["0000", "1000"])
                self.assertEqual(facts["geometry"]["pageCount"], pages)
                self.assertEqual(facts["geometry"]["blockCount"], blocks)
                self.assertEqual(facts["geometry"]["sectorCount"], sectors)
                self.assertEqual(pages * 256, capacity)
                self.assertEqual(blocks * 65536, capacity)
                self.assertEqual(sectors * 4096, capacity)
                timing = facts["timing"]
                self.assertEqual(timing["writeStatusMaxMs"], 15)
                self.assertEqual(timing["pageProgramMaxMs"], 5)
                self.assertEqual(timing["sectorEraseMaxMs"], 300)
                self.assertEqual(timing["blockEraseMaxMsByCycleCondition"],
                                 {"lessThan10000": 2000, "greaterThan10000": 5300})
                self.assertEqual(timing["chipEraseTypicalMs"], chip_typical)
                self.assertEqual(timing["chipEraseMaxMsByCycleCondition"],
                                 {"lessThan10000": chip_low, "greaterThan10000": chip_high})
                self.assertFalse(timing["enduranceBoundaryMaxSpecified"])
                self.assertEqual(facts["hostStatusEditor"]["writeTimeoutMs"], 1000)
                self.assertEqual(facts["powerOn"]["csLowDelayMinUs"], 10)
                self.assertEqual((facts["powerOn"]["writeDelayMinMs"], facts["powerOn"]["writeDelayMaxMs"]),
                                 (1, 10))
                self.assertEqual(facts["powerDown"]["releaseWithReadMaxUs"], 1.8)
                self.assertEqual(record["documents"][0]["version"], ["05"])
                self.assertEqual(record["documents"][0]["publicationDate"], "2012-08-14")
                self.assertEqual(record["documents"][0]["pageCount"], 37)
                self.assertEqual(record["orderingInformation"]["speedCode"], speed_code)
                self.assertEqual(record["orderingInformation"]["modelNumberToSoBodyMils"], {"01": 208, "04": 150})
                self.assertEqual(record["remainingFields"], ["Erase-time endurance boundary"])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], chip["statusRegisters"])
        self.assertEqual(self.reviews["S25FL204K"]["protocolFacts"]["protection"]["protectedBytesByBpCode"],
                         [0, 65536, 131072, 262144, 524288, 524288, 524288, 524288,
                          0, 516096, 507904, 491520, 458752, 393216, 262144, 524288])
        eight = self.reviews["S25FL208K"]
        self.assertEqual(eight["protocolFacts"]["protection"]["protectedBytesByBpCode"],
                         [0, 65536, 131072, 262144, 524288, 1048576, 1048576, 1048576,
                          0, 1040384, 1032192, 1015808, 983040, 917504, 786432, 1048576])
        resolved = {d["field"] for d in eight["documentDiscrepancies"] if d.get("resolvedForCatalogFields")}
        self.assertIn("Page-count statement", resolved)
        self.assertIn("Protection-table full-array block counts", resolved)

    def test_spansion_128p_129p_common_fields_and_unresolved_variants(self):
        expected = {
            "S25FL128P": ("*M", "12", 44, 49, 100, 3000, 12000, 768000, "03"),
            "S25FL129P": ("*J", "08", 65, 69, 50, 2000, 8000, 256000, "4D"),
        }
        for base, (version, earlier, pages, earlier_pages, status_ms, sector64_ms,
                   sector256_ms, chip_ms, extended_length) in expected.items():
            for suffix in ("", "......0", "......1"):
                model = base + suffix
                with self.subTest(model=model):
                    chip, record = self.chips[model], self.reviews[model]
                    self.assertEqual(chip["geometry"], dict(capacityBytes=16777216, pageBytes=256))
                    self.assertEqual(chip["idMatch"], [dict(value="012018", mask="FFFFFF")])
                    self.assertEqual(chip["clockHz"], 468750)
                    self.assertNotIn("profile", chip)
                    status = chip["statusRegisters"]
                    sr = status["registers"][0]
                    self.assertEqual(sr["bits"][:5], ["WIP", "WEL", "BP0", "BP1", "BP2"])
                    self.assertEqual(sr["bits"][7], "SRWD")
                    self.assertEqual((sr["editableMask"], sr["readOnlyMask"], sr["oneTimeMask"]),
                                     ("1C", "E3", "00"))
                    facts = record["protocolFacts"]
                    self.assertTrue(facts["selectionOnly"])
                    self.assertEqual(facts["spiModes"], [0, 3])
                    self.assertEqual(facts["addressBytes"], 3)
                    self.assertEqual((facts["readId"]["opcode"], facts["readId"]["dummyBytes"],
                                      facts["readId"]["catalogResponseBytes"]), ("9F", 0, 3))
                    self.assertEqual(facts["readId"]["sectorPrefixBytes"], 5)
                    variants = facts["readId"]["variants"]
                    self.assertEqual([(v["sectorBytes"], v["sectorCount"], v["responsePrefixHex"])
                                      for v in variants],
                                     [(262144, 64, "012018" + extended_length + "00"),
                                      (65536, 256, "012018" + extended_length + "01")])
                    for variant in variants:
                        self.assertEqual(variant["sectorBytes"] * variant["sectorCount"], 16777216)
                    self.assertEqual(facts["read90"]["addressZeroResponseHex"], "0117")
                    self.assertEqual(facts["read90"]["addressOneResponseHex"], "1701")
                    self.assertNotIn("responseHex", facts["electronicSignature"])
                    self.assertEqual((facts["read"]["opcode"], facts["read"]["dummyBytes"],
                                      facts["read"]["maxClockHz"]), ("03", 0, 40000000))
                    self.assertEqual((facts["fastRead"]["opcode"], facts["fastRead"]["dummyBytes"]),
                                     ("0B", 1))
                    self.assertEqual((facts["pageProgram"]["opcode"], facts["pageProgram"]["dataBytesMax"]),
                                     ("02", 256))
                    timing = facts["timing"]
                    self.assertEqual(timing["writeStatusMaxMs"], status_ms)
                    self.assertEqual(timing["pageProgramMaxMs"], 3)
                    self.assertEqual(timing["sector64EraseMaxMs"], sector64_ms)
                    self.assertEqual(timing["sector256EraseMaxMs"], sector256_ms)
                    self.assertEqual(timing["chipEraseMaxMs"], chip_ms)
                    self.assertEqual(facts["hostStatusEditor"]["writeTimeoutMs"], 1000)
                    self.assertGreaterEqual(1000, status_ms)
                    self.assertEqual(facts["powerOn"]["operationWaitMinUs"], 300)
                    ordering = record["orderingInformation"]
                    self.assertEqual([ordering["orderingCodeToSectorBytes"][k] for k in ("00", "01")],
                                     [65536, 262144])
                    self.assertEqual(ordering["extendedIdByteToSectorBytes"],
                                     {"00": 262144, "01": 65536})
                    self.assertFalse(ordering["catalogVariantAssociationVerified"])
                    self.assertEqual(record["documents"][0]["version"], [version])
                    self.assertEqual(record["documents"][0]["pageCount"], pages)
                    self.assertEqual(record["documents"][1]["version"], [earlier])
                    self.assertEqual(record["documents"][1]["pageCount"], earlier_pages)
                    self.assertEqual(record["documents"][1]["path"],
                                     "datasheets/spansion/" + base + "-Spansion.pdf")
                    self.assertEqual(record["pdfToPrintedPages"]["2"], 3)
                    self.assertEqual(record["status"], "fields-reviewed")
                    self.assertIn("Catalog variant association", record["remainingFields"])
                    self.assertIn("Electronic signature response byte", record["remainingFields"])
                    self.assertNotIn("statusRegisters.layout", record["reviewedFields"])
                    self.assertFalse(record["verification"]["exactCatalogVariantAssociationVerified"])
                    if base == "S25FL128P":
                        self.assertEqual(sr["bits"][5], "S5")
                        self.assertEqual(len(status["registers"]), 1)
                        self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0])])
                        self.assertEqual(facts["statusLayoutReferences"]["preservedUnresolvedMask"], "20")
                        self.assertEqual([(e["opcodes"], e["sizeBytes"]) for e in facts["erase"]],
                                         [(["D8"], 262144), (["20", "D8"], 65536)])
                        self.assertIn("64 KB status bit 5 write behavior", record["remainingFields"])
                        self.assertIn("RDID data length", record["remainingFields"])
                    else:
                        self.assertEqual(sr["bits"][5:7], ["E_ERR", "P_ERR"])
                        cr = status["registers"][1]
                        self.assertEqual(cr["bits"][2], "C2")
                        self.assertEqual((cr["readCommand"], cr["editableMask"], cr["readOnlyMask"]),
                                         ("35", "00", "FF"))
                        self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])])
                        self.assertEqual(facts["statusWrite"]["registerOrder"], ["SR1", "CR1"])
                        self.assertEqual(facts["configuration"]["oneTimeMaskByVariant"],
                                         {"Uniform 256 KB": "28", "Uniform 64 KB": "2C"})
                        self.assertEqual(facts["parameterErase"]["opcodes"], {"20": 4096, "40": 8192})
                        self.assertEqual(timing["parameterEraseMaxMs"], 800)
                        self.assertEqual(facts["clearStatus"]["opcode"], "30")
                        self.assertFalse(facts["clearStatus"]["writeEnableRequired"])
                        self.assertEqual(facts["otp"]["programDataBytes"], 1)
                        self.assertTrue(facts["otp"]["lockBitOneMeansLocked"])
                        self.assertIn("RDID extended-data length", record["remainingFields"])
                        self.assertIn("Initial ESN data and lock state", record["remainingFields"])

    def test_spansion_a_earlier_publications_preserve_unresolved_fields(self):
        expected = {
            "S25FL016A": ("C0", "2006-08-28", 34, 6),
            "S25FL032A": ("A Amendment 0", "2005-08-10", 40, 7),
            "S25FL064A": ("A Amendment 0", "2005-04-26", 41, 7),
        }
        for model, (version, date, pages, count) in expected.items():
            with self.subTest(model=model):
                record = self.reviews[model]
                earlier = next(document for document in record["documents"]
                               if document["version"] == [version])
                comparison = next(item for item in record["earlierPublicationComparisons"]
                                  if item["document"] == earlier["path"])
                self.assertEqual(earlier["version"], [version])
                self.assertEqual(earlier["publicationDate"], date)
                self.assertEqual(earlier["pageCount"], pages)
                self.assertEqual(comparison["document"], earlier["path"])
                self.assertEqual(comparison["protectionTableNonzeroDistinctSizes"], count)
                self.assertEqual(comparison["protectedBytesByBpCode"],
                                 record["protocolFacts"]["protection"]["protectedBytesByBpCode"])
                self.assertFalse(comparison["resolvesAllRemainingFields"])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertIn("protection-size summary", record["remainingFields"])
        comparison = self.reviews["S25FL032A"]["earlierPublicationComparisons"][-1]
        self.assertEqual(comparison["packingDefinedCodes"], ["0", "1", "3"])
        self.assertEqual(comparison["packingValidTableCodes"], ["1", "3"])
        self.assertIn("packing-code availability", self.reviews["S25FL032A"]["remainingFields"])
        comparison = self.reviews["S25FL064A"]["earlierPublicationComparisons"][-1]
        self.assertEqual((comparison["readNarrativeMaxHz"], comparison["readAcMaxHz"]),
                         (25000000, 25000000))
        self.assertEqual(comparison["orderingPackageDefinedCodes"], ["M"])
        self.assertIn("READ maximum clock", self.reviews["S25FL064A"]["remainingFields"])
        self.assertIn("ordering package N", self.reviews["S25FL064A"]["remainingFields"])
        self.assertEqual(self.reviews["S25FL064K"]["status"], "pending")
        self.assertFalse(self.reviews["S25FL064K"].get("verifiedValues"))

    def test_spansion_128k_exact_id_status_and_unresolved_timing(self):
        chip, record = self.chips["S25FL128K"], self.reviews["S25FL128K"]
        self.assertEqual(chip["geometry"], dict(capacityBytes=16777216, pageBytes=256))
        self.assertEqual(chip["idMatch"], [dict(value="EF4018", mask="FFFFFF")])
        self.assertEqual(chip["clockHz"], 468750)
        self.assertEqual(chip["voltageMv"]["selected"], 0)
        self.assertNotIn("profile", chip)
        sr1, sr2 = chip["statusRegisters"]["registers"]
        self.assertEqual(sr1["bits"], ["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "SEC", "SRP0"])
        self.assertEqual((sr1["editableMask"], sr1["readOnlyMask"], sr1["oneTimeMask"]),
                         ("1C", "E3", "00"))
        self.assertEqual((sr2["readCommand"], sr2["editableMask"], sr2["readOnlyMask"]),
                         ("35", "00", "FF"))
        self.assertEqual(sr2["bits"][3:6], ["LB1(OTP)", "LB2(OTP)", "LB3(OTP)"])
        self.assertEqual(chip["statusRegisters"]["writeCommands"],
                         [dict(command="01", registers=[0, 1])])
        facts = record["protocolFacts"]
        self.assertTrue(facts["selectionOnly"])
        self.assertEqual(facts["spiModes"], [0, 3])
        self.assertEqual(facts["addressBytes"], 3)
        self.assertEqual((facts["readId"]["opcode"], facts["readId"]["dummyBytes"],
                          facts["readId"]["responseBytes"], facts["readId"]["responseHex"]),
                         ("9F", 0, 3, "EF4018"))
        self.assertEqual(facts["read90"]["addressZeroResponseHex"], "EF17")
        self.assertEqual(facts["read90"]["addressOneResponseHex"], "17EF")
        self.assertEqual(facts["electronicSignature"]["responseHex"], "17")
        self.assertEqual((facts["read"]["opcode"], facts["read"]["dummyBytes"],
                          facts["read"]["maxClockHz"]), ("03", 0, 33000000))
        write = facts["statusWrite"]
        self.assertEqual((write["opcode"], write["dataBytes"], write["registerOrder"]),
                         ("01", 2, ["SR1", "SR2"]))
        self.assertEqual(write["nonVolatileWriteEnableOpcode"], "06")
        self.assertEqual(write["volatileWriteEnableOpcode"], "50")
        self.assertFalse(write["volatileWriteSetsWel"])
        self.assertEqual(write["volatileWriteBusy"], 0)
        self.assertEqual(write["singleByteWriteClearsSr2Mask"], "43")
        self.assertEqual(write["singleByteWriteClears"], ["CMP", "QE", "SRP1"])
        self.assertEqual(write["deviceReadOnlyMasks"], ["03", "84"])
        self.assertEqual(write["documentedOtpMasks"], ["00", "38"])
        self.assertEqual(write["editorEditableMasks"], ["1C", "00"])
        self.assertEqual(write["editorPreservedMasks"], ["E3", "FF"])
        self.assertEqual(facts["pageProgram"]["wrapBoundaryBytes"], 256)
        self.assertEqual([(e["opcode"], e["sizeBytes"]) for e in facts["erase"]],
                         [("20", 4096), ("52", 32768), ("D8", 65536)])
        self.assertEqual(facts["chipErase"]["opcodes"], ["C7", "60"])
        timing = facts["timing"]
        self.assertEqual(timing["writeStatusMaxMs"], 15)
        self.assertEqual(timing["pageProgramMaxMs"], 3)
        self.assertEqual(timing["sectorEraseMaxMsByCycleCondition"],
                         {"lessThan50000": 200, "greaterThan50000AndLessThan100000": 400})
        self.assertFalse(timing["sectorEraseBoundaryMaxSpecified"])
        self.assertEqual((timing["block32EraseMaxMs"], timing["block64EraseMaxMs"],
                          timing["chipEraseMaxMs"]), (800, 1000, 40000))
        self.assertEqual(facts["hostStatusEditor"]["writeTimeoutMs"], 1000)
        self.assertEqual(facts["hostStatusEditor"]["dataBytes"], 2)
        self.assertIsNone(facts["protection"]["protectedBytesByBpCodeWhenCmp0Sec1"][6])
        self.assertFalse(facts["protection"]["sec1Bp110Specified"])
        self.assertFalse(facts["read94"]["framingResolved"])
        self.assertFalse(facts["octalWordQuadIoRead"]["dummyClocksResolved"])
        self.assertEqual(facts["octalWordQuadIoRead"]["initialFigureDummyClocks"], 2)
        self.assertEqual(facts["octalWordQuadIoRead"]["narrativeDummyClocks"], 0)
        self.assertEqual(record["orderingInformation"]["modelNumber"], "00")
        self.assertEqual(record["documents"][0]["version"], ["02"])
        self.assertEqual(record["documents"][0]["publicationDate"], "2011-04-01")
        self.assertEqual(record["documents"][0]["pageCount"], 59)
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(record["remainingFields"],
                         ["Sector-erase endurance boundaries", "SEC=1 BP=110 protection coverage",
                          "94h ID-read framing", "E3h initial dummy clocks"])
        self.assertFalse(record["verification"]["programEraseExecutorConfigured"])

    def test_spansion_040a_explicit_variants_and_sector_tables(self):
        expected = {
            "S25FL040A": ("010212", "00", [65536] * 8, "top",
                          [0, 65536, 131072, 262144, 524288, 524288, 524288, 524288]),
            "S25FL040A_TOP": ("010225", "01", [65536] * 7 + [12288, 12288, 4096, 4096, 16384, 16384],
                              "top", [0, 16384, 32768, 65536, 131072, 262144, 524288, 524288]),
            "S25FL040A_BOT": ("010226", "02", [16384, 16384, 4096, 4096, 12288, 12288] + [65536] * 7,
                              "bottom", [0, 16384, 32768, 65536, 131072, 262144, 524288, 524288]),
        }
        for model, (jedec, code, sizes, protected_end, protected_bytes) in expected.items():
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=jedec, mask="FFFFFF")])
                sr, = chip["statusRegisters"]["registers"]
                self.assertEqual((sr["editableMask"], sr["readOnlyMask"]), ("1C", "E3"))
                self.assertNotIn("profile", chip)
                facts = record["protocolFacts"]
                self.assertEqual(facts["spiModes"], [0, 3])
                self.assertEqual(facts["readId"]["responseHex"], jedec)
                self.assertEqual((facts["readId"]["opcode"], facts["readId"]["responseBytes"]), ("9F", 3))
                self.assertIn(26, facts["readId"]["pages"])
                self.assertEqual(facts["read90"]["addressZeroResponseHex"], "01" + jedec[-2:])
                self.assertEqual(facts["electronicSignature"]["responseHex"], "12")
                self.assertEqual(facts["variant"]["orderingModelNumber"], code)
                self.assertEqual(facts["geometry"]["sectorSizesAscendingAddress"], sizes)
                self.assertEqual(facts["geometry"]["sectorCount"], len(sizes))
                self.assertEqual(sum(sizes), 524288)
                self.assertEqual(facts["erase"][0]["sectorSizesAscendingAddress"], sizes)
                self.assertEqual(facts["erase"][0]["opcode"], "D8")
                self.assertEqual(facts["protection"]["protectedEnd"], protected_end)
                self.assertEqual(facts["protection"]["protectedBytesByBpCode"], protected_bytes)
                self.assertEqual(facts["timing"]["read03TextMaxHz"], 33000000)
                self.assertEqual(facts["timing"]["read03AcMaxHz"], 25000000)
                self.assertEqual(facts["timing"]["writeStatusMaxMs"], 150)
                self.assertEqual(facts["timing"]["chipEraseMaxMs"], 24000)
                self.assertEqual(facts["hostStatusEditor"]["writeTimeoutMs"], 1000)
                self.assertEqual(facts["powerOn"]["operationWaitMinMs"], 10)
                self.assertEqual(record["documents"][0]["version"], ["B0"])
                self.assertEqual(record["pdfToPrintedPages"]["29"], 27)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertIn("READ maximum clock", record["remainingFields"])
                self.assertIn("Sector-count summary", record["remainingFields"])
                self.assertIn("Status BP-size summary", record["remainingFields"])
                self.assertIn("Sector erase CS termination", record["remainingFields"])
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
        self.assertIn("Bottom-boot unprotected sector labels", self.reviews["S25FL040A_BOT"]["remainingFields"])


    def test_spansion_1xxk_direct_status_reads_and_conditional_writes(self):
        models = (("S25FL116K", "014015", 2097152, 64000),
                  ("S25FL132K", "014016", 4194304, 128000),
                  ("S25FL164K", "014017", 8388608, 256000))
        for model, identifier, capacity, chip_erase_ms in models:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status, facts = chip["statusRegisters"], record["protocolFacts"]
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "33"])
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all((r["editableMask"], r["readOnlyMask"]) == ("00", "FF")
                                    for r in status["registers"]))
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
                self.assertEqual(facts["statusRead"]["addressBytes"], 0)
                self.assertEqual(facts["statusRead"]["dummyBytes"], 0)
                self.assertTrue(facts["statusRead"]["sr1AvailableWhileBusy"])
                self.assertTrue(facts["statusRead"]["sr2Sr3StandbyOnly"])
                self.assertEqual(facts["statusWrite"]["registerOrder"], ["SR1", "SR2", "SR3"])
                self.assertEqual(facts["statusWrite"]["singleByteWhenSrp1ZeroClears"], ["CMP", "QE"])
                self.assertTrue(facts["statusWrite"]["singleByteWhenSrp1OnePreservesSr2"])
                self.assertTrue(facts["statusWrite"]["oneOrTwoBytesPreserveSr3"])
                self.assertFalse(facts["statusWrite"]["volatileEnableSetsWel"])
                self.assertFalse(facts["statusWrite"]["volatileSrp1WritableResolved"])
                self.assertEqual(facts["statusAccess"]["sr1DeviceWritableMask"], "FC")
                self.assertEqual(facts["statusAccess"]["sr2UserOtpMask"], "38")
                self.assertEqual(facts["statusAccess"]["sr2FactoryOtpMask"], "04")
                self.assertTrue(facts["statusAccess"]["lb0ReadDontCare"])
                self.assertEqual(facts["statusAccess"]["q1QeFixedValue"], 1)
                self.assertEqual(facts["timing"]["writeStatusMaxMsByCycleCount"],
                                 {"10000": 30, "100000": 85})
                self.assertFalse(facts["timing"]["otherWriteStatusCycleCountsSpecified"])
                self.assertEqual(facts["timing"]["chipEraseMaxMs"], chip_erase_ms)
                self.assertEqual(facts["timing"]["sectorEraseMaxMs"], 450)
                self.assertEqual(facts["uniqueId"]["addressHex"], "0000F8")
                self.assertEqual(facts["uniqueId"]["responseBytes"], 8)
                self.assertEqual(facts["uniqueId"]["dummyBytes"], 1)
                self.assertEqual(facts["dualIoRead"]["legacyMaxClockHz"], 88000000)
                self.assertEqual(facts["quadIoRead"]["legacyMaxClockHz"], 78000000)
                self.assertEqual(facts["burstWrap"]["lengthMask"], "60")
                self.assertEqual(facts["burstWrap"]["lengthBytesByCode"], [8, 16, 32, 64])
                self.assertEqual([(e["opcode"], e["sizeBytes"]) for e in facts["erase"]],
                                 [("20", 4096), ("D8", 65536)])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertIn("WRSR maximum at other endurance counts", record["remainingFields"])
                self.assertIn("Volatile SRP1 write permission", record["remainingFields"])
                self.assertEqual(record["documents"][0]["publicationNumber"], "002-00497")
                self.assertEqual(record["documents"][1]["publicationNumber"], "S25FL1-K_00")
                self.assertEqual(record["documents"][1]["version"], ["03"])
                self.assertFalse(record["verification"]["statusExecutorSupports33"])
                if model == "S25FL116K":
                    self.assertNotIn("pointerProtection", facts)
                    self.assertTrue(facts["statusRead"]["sr3ContinuousUpdated"])
                else:
                    self.assertEqual(facts["statusRead"]["sr3ResponseOrder"],
                                     ["SR3", "A23-A16", "A15-A8"])
                    self.assertEqual(facts["statusRead"]["sr3DefinedResponseBytes"], 3)
                    self.assertFalse(facts["statusRead"]["sr3SubsequentBytesDefined"])
                    self.assertFalse(facts["protection"]["secOneBp110Specified"])
                    self.assertIn("SEC=1 BP=110 protection coverage", record["remainingFields"])
        self.assertIn("CMP=1 BP=101 protected-density column",
                      self.reviews["S25FL164K"]["remainingFields"])

    def test_spansion_116k_216k_common_status_is_read_only(self):
        model = "S25FL116K/S25FL216K"
        chip, record = self.chips[model], self.reviews[model]
        status = chip["statusRegisters"]
        register, = status["registers"]
        self.assertEqual(status["source"], "Datasheet")
        self.assertEqual(status["protocol"], "catalog-status-v1")
        self.assertEqual(register["readCommand"], "05")
        self.assertEqual(register["bits"], ["BUSY", "WEL", "BP0", "BP1", "BP2", "S5", "S6", "S7"])
        self.assertEqual((register["editableMask"], register["readOnlyMask"]), ("00", "FF"))
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(record["verifiedValues"]["statusRegisters.commonReadLayout"], status)
        self.assertNotIn("statusRegisters.layout", record["reviewedFields"])
        physical = record["protocolFacts"]["ByModel"]
        self.assertEqual(physical["S25FL116K"]["statusWrite"]["dataBytesMax"], 3)
        two = physical["S25FL216K"]
        self.assertEqual(two["statusWrite"]["dataBytes"], 1)
        self.assertEqual(two["statusWrite"]["deviceWritableMask"], "BC")
        self.assertEqual(two["statusLayout"]["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "", "SRP"])
        self.assertEqual(two["protection"]["protectedBlocksByBpCode"],
                         [0, 1, 2, 4, 8, 16, 32, 32, 32, 32, 16, 24, 28, 30, 31, 32])
        self.assertEqual(two["timing"]["blockEraseMaxMsByCycleCondition"],
                         {"lessThan10000": 1500, "greaterThan10000": 4000})
        self.assertEqual(two["timing"]["chipEraseMaxMsByCycleCondition"],
                         {"lessThan10000": 25000, "greaterThan10000": 30000})
        self.assertFalse(two["timing"]["enduranceBoundaryMaxSpecified"])
        self.assertEqual(two["powerOn"]["writeDelayMinMs"], 1)
        self.assertEqual(two["powerOn"]["writeDelayMaxMs"], 10)
        self.assertEqual(two["geometry"]["pageCount"], 8192)
        self.assertEqual(two["readId"]["responseHex"], "014015")
        self.assertEqual(record["selectionSettings"]["supplyMv"], 2700)
        self.assertTrue(record["selectionSettings"]["withinBothReadClockLimits"])
        self.assertIn("S25FL216K erase-time endurance boundary", record["remainingFields"])
        self.assertTrue(record["verification"]["statusEditorReadOnly"])
        self.assertEqual(len(record["documents"]), 3)


    def test_spansion_l_volatile_status_names_and_read_only_catalog(self):
        for model in ("S25FL064L", "S25FL128L", "S25FL256L"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "07"])
                self.assertEqual(status["registers"][1]["bits"],
                                 ["SRP1", "QUAD", "LB0", "LB1", "LB2", "LB3", "CMP", "SUS"])
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all((r["editableMask"], r["readOnlyMask"], r["oneTimeMask"]) ==
                                    ("00", "FF", "00") for r in status["registers"]))
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
                access = record["protocolFacts"]["statusAccess"]
                self.assertEqual(access["srp1Storage"], "volatile")
                self.assertEqual(access["srp1DefaultStorage"], "OTP in CR1NV[0]")
                self.assertEqual(access["securityLockReadStorage"], "read-only volatile copies of CR1NV[5:2]")
                self.assertFalse(access["softwareResetClearsSrp1"])
                self.assertFalse(record["verification"]["statusEditorConfigured"])

    def test_spansion_l_address_commands_and_distinct_time_limits(self):
        expected = (("S25FL064L", "016017", 8388608, 1200, 1350, 320, 600, 1150, 150000),
                    ("S25FL128L", "016018", 16777216, 750, 1200, 250, 363, 725, 180000),
                    ("S25FL256L", "016019", 33554432, 750, 1200, 250, 363, 725, 360000))
        for model, identifier, capacity, register_ms, program_us, sector_ms, half_ms, block_ms, chip_ms in expected:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(facts["readId"]["responseHex"], identifier)
                self.assertEqual(facts["addressing"]["defaultAddressBytes"], 3)
                self.assertEqual(facts["addressing"]["enter4ByteOpcode"], "B7")
                self.assertEqual(facts["addressing"]["exit4ByteOpcode"], "E9")
                self.assertEqual(facts["read"]["fixed4ByteOpcode"], "13")
                self.assertEqual(facts["pageProgram"]["fixed4ByteOpcode"], "12")
                self.assertEqual([(e["opcode"], e["fixed4ByteOpcode"], e["sizeBytes"]) for e in facts["erase"]],
                                 [("20", "21", 4096), ("52", "53", 32768), ("D8", "DC", 65536)])
                timing = facts["timing"]
                self.assertEqual((timing["registerWriteMaxMs"], timing["pageProgramMaxUs"],
                                  timing["sectorEraseMaxMs"], timing["halfBlockEraseMaxMs"],
                                  timing["blockEraseMaxMs"], timing["chipEraseMaxMs"]),
                                 (register_ms, program_us, sector_ms, half_ms, block_ms, chip_ms))
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                self.assertEqual(record["selectionSettings"]["clockHz"], chip["clockHz"])
                self.assertTrue(record["selectionSettings"]["supplyUnspecified"])

    def test_spansion_l_register_frames_and_error_recovery(self):
        for model in ("S25FL064L", "S25FL128L", "S25FL256L"):
            with self.subTest(model=model):
                facts = self.reviews[model]["protocolFacts"]
                direct = facts["statusRead"]
                self.assertEqual(direct["opcodes"], ["05", "07", "35", "15", "33"])
                self.assertEqual((direct["addressBytes"], direct["dummyBytes"]), (0, 0))
                self.assertTrue(direct["availableWhileBusy"])
                self.assertEqual(direct["qpiUnsupportedOpcodes"], ["07", "35", "15", "33"])
                write = facts["statusWrite"]
                self.assertEqual(write["registerOrder"], ["SR1", "CR1", "CR2", "CR3"])
                self.assertEqual((write["dataBytesMin"], write["dataBytesMax"]), (1, 4))
                self.assertTrue(write["singleBytePreservesConfiguration"])
                self.assertFalse(write["volatileEnableSetsWel"])
                self.assertTrue(write["errorKeepsWipSet"])
                self.assertEqual(write["clearStatusOpcode"], "30")
                self.assertTrue(write["resetIgnoredDuringNonvolatileWrite"])
                any_read = facts["readAnyRegister"]
                self.assertEqual(any_read["opcode"], "65")
                self.assertEqual(any_read["addressBytesByAds"], [3, 4])
                self.assertEqual(any_read["dummyCyclesRegister"], "CR3V[3:0]")
                self.assertFalse(any_read["addressAutoIncrement"])
                self.assertTrue(any_read["nonvolatileRegisterAddressesReturnVolatileCopies"])

    def test_spansion_l_current_publications_and_unresolved_manual_fields(self):
        for model, revision, date, count in (("S25FL064L", "*H", "2023-04-17", 172),
                                             ("S25FL128L", "*N", "2025-09-17", 184),
                                             ("S25FL256L", "*N", "2025-09-17", 184)):
            with self.subTest(model=model):
                record = self.reviews[model]
                document = next(d for d in record["documents"] if d["path"] == record["protocolFacts"]["document"])
                self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                                 ([revision], date, count))
                self.assertTrue(document["url"].startswith("https://www.infineon.cn/"))
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertIn("PRL NVLOCK footnote conflict", record["remainingFields"])
                if model == "S25FL064L":
                    self.assertIn("SEC=1 BP=110 protection range", record["remainingFields"])
                    self.assertIn("CMP=1 BP=101 protected-density conflict", record["remainingFields"])
                    self.assertEqual(record["protocolFacts"]["timing"]["registerWriteMaxMs"], 1200)
                else:
                    self.assertIn("Multi-byte programming-time formula", record["remainingFields"])
                    self.assertFalse(record["protocolFacts"]["timing"]["multiByteFormulaResolved"])


    def test_spansion_127s_status_contains_architecture_and_buffer_options(self):
        for model in ("S25FL127S-256kB", "S25FL127S-64kB"):
            with self.subTest(model=model):
                status = self.chips[model]["statusRegisters"]
                self.assertEqual(status["registers"][2]["bits"],
                                 ["PS", "ES", "", "", "", "IO3R_O(OTP)", "02h_O(OTP)", "D8h_O(OTP)"])
                self.assertEqual(status["registers"][1]["bits"][4], "DNU(OTP)")
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "07"])
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all(r["editableMask"] == "00" and r["readOnlyMask"] == "FF"
                                    for r in status["registers"]))
                self.assertEqual(self.reviews[model]["verifiedValues"]["statusRegisters.layout"], status)

    def test_spansion_127s_geometry_is_selected_by_independent_otp_bits(self):
        for model, architecture, page_bytes in (("S25FL127S-256kB", 1, 512),
                                                ("S25FL127S-64kB", 0, 256)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(chip["geometry"]["pageBytes"], page_bytes)
                self.assertEqual(facts["configuration"]["pageBytesBySr2Bit6"], [256, 512])
                self.assertEqual(facts["configuration"]["eraseBytesBySr2Bit7"], [65536, 262144])
                self.assertEqual(facts["configuration"]["pageBufferOtpMask"], "40")
                self.assertEqual(facts["configuration"]["eraseSizeOtpMask"], "80")
                self.assertFalse(facts["configuration"]["sectorSizeDeterminesPageBufferSize"])
                self.assertEqual(record["selectionSettings"]["architectureSr2Bit7"], architecture)
                self.assertNotIn("geometry.pageBytes", record["reviewedFields"])
                self.assertNotIn("geometry.pageBytes", record["verifiedValues"])
                self.assertIn("Page-buffer setting for selected catalogue variant", record["remainingFields"])
                self.assertEqual(facts["readId"]["responseHex"], "012018")
                self.assertEqual(facts["readId"]["extendedPrefixByArchitecture"],
                                 ["0120184D0180", "0120184D0080"])
                self.assertFalse(facts["readId"]["catalogPrefixDistinguishesArchitecture"])

    def test_spansion_127s_register_write_erase_and_conditional_timing(self):
        for model, bulk_ms in (("S25FL127S-256kB", 200000), ("S25FL127S-64kB", 210000)):
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                write = facts["statusWrite"]
                self.assertEqual(write["registerOrder"], ["SR1", "CR1", "SR2"])
                self.assertEqual(write["dataBytesByQuad"], [[1, 2, 3], [2, 3]])
                self.assertEqual(write["enableOpcode"], "06")
                self.assertEqual(facts["addressing"]["register"], "BAR")
                self.assertEqual(facts["addressing"]["writeOpcode"], "17")
                self.assertFalse(facts["addressing"]["writeEnableRequired"])
                self.assertEqual(facts["addressing"]["extendedAddressMask"], "80")
                self.assertEqual(facts["parameterErase"]["opcode"], "20")
                self.assertTrue(facts["parameterErase"]["ignoredWhenSr2Bit7One"])
                self.assertEqual(facts["sectorErase"]["opcode"], "D8")
                self.assertEqual(facts["sectorErase"]["fixed4ByteOpcode"], "DC")
                self.assertTrue(facts["bulkErase"]["skipsDybPpbProtectedSectors"])
                self.assertFalse(facts["bulkErase"]["setsEraseErrorForProtectedSectors"])
                timing = facts["timing"]
                self.assertEqual(timing["registerWriteMaxMs"], 780)
                self.assertEqual(timing["pageProgramMaxUsByBufferSize"], {"256": 1185, "512": 1480})
                self.assertEqual(timing["physicalSectorEraseMaxMs"], 780)
                self.assertEqual(timing["logical64KiBParameterEraseMaxMs"], 12600)
                self.assertEqual(timing["logical256KiBEraseMaxMs"], 3120)
                self.assertEqual(timing["selectedArchitectureBulkEraseMaxMs"], bulk_ms)
                self.assertEqual(timing["maximumConditionTemperatureC"], 90)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertIn("ECCRD maximum clock", record["remainingFields"])
                document = next(d for d in record["documents"] if d["path"] == facts["document"])
                self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                                 (["*K"], "2022-07-25", 174))

    def test_spansion_fl512s_uniform_geometry_and_status_fields(self):
        chip, record = self.chips["S25FL512S"], self.reviews["S25FL512S"]
        status = chip["statusRegisters"]
        self.assertEqual(status["registers"][1]["bits"],
                         ["FREEZE", "QUAD", "", "BPNV(OTP)", "DNU", "TBPROT(OTP)", "LC0", "LC1"])
        self.assertEqual(chip["geometry"], dict(capacityBytes=67108864, pageBytes=512))
        self.assertEqual(chip["idMatch"], [dict(value="010220", mask="FFFFFF")])
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
        self.assertEqual(record["verifiedValues"]["geometry.pageBytes"], 512)
        self.assertEqual(record["protocolFacts"]["geometry"]["uniformSectorBytes"], 262144)
        self.assertEqual(record["protocolFacts"]["geometry"]["uniformSectorCount"], 256)
        self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
        self.assertEqual(chip["voltageMv"]["selected"], 0)
        self.assertEqual(chip["clockHz"], 0)

    def test_spansion_fl512s_register_timeout_and_temperature_grade_limits(self):
        record = self.reviews["S25FL512S"]
        facts = record["protocolFacts"]
        self.assertEqual(facts["statusWrite"]["dataBytesByQuad"], [[1, 2], [2]])
        self.assertEqual(facts["timing"]["registerWriteMaxMs"], 2000)
        self.assertEqual(facts["timing"]["pageProgramMaxUsByTemperatureGrade"], {"I": 750, "V": 1300})
        self.assertEqual(facts["timing"]["sectorEraseMaxMs"], 2600)
        self.assertEqual(facts["timing"]["bulkEraseMaxMs"], 460000)
        self.assertEqual(facts["timing"]["maximumConditionTemperatureC"], 90)
        self.assertEqual(facts["addressing"]["bankAddressMask"], "03")
        self.assertFalse(facts["addressing"]["writeEnableRequired"])
        self.assertFalse(facts["bankRegisterAccess"]["deepPowerDownSupported"])
        self.assertEqual(facts["sectorErase"]["fixed4ByteOpcode"], "DC")
        self.assertEqual(facts["reset"]["opcode"], "F0")
        self.assertFalse(facts["reset"]["softwareResetClearsFreeze"])
        document = next(d for d in record["documents"] if d["path"] == facts["document"])
        self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                         (["*U"], "2025-04-03", 167))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertIn("CR1 bit 4 DNU and RFU descriptions", record["remainingFields"])
        self.assertIn("FREEZE bit index in reset description", record["remainingFields"])

    def test_spansion_fs128s_fs256s_fs512s_volatile_status_and_publications(self):
        models = ("S25FS128S", "S25FS256S", "S25FS512S",
                  "S25FS128S Large Sectors", "S25FS128S Small Sectors")
        for model in models:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual([r["name"] for r in status["registers"]], ["SR1V", "CR1V", "SR2V"])
                self.assertEqual(status["registers"][1]["bits"],
                                 ["FREEZE", "QUAD", "TBPARM", "BPNV", "", "TBPROT", "", ""])
                self.assertEqual(status["registers"][2]["bits"],
                                 ["PS", "ES", "ESTAT", "", "", "", "", ""])
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
                self.assertEqual(record["protocolFacts"]["statusAccess"]["cr1VolatileShadowMask"], "2C")
                self.assertEqual(record["protocolFacts"]["statusWrite"]["dataBytes"], [1, 2])
                self.assertTrue(record["protocolFacts"]["statusWrite"]["textAndFiguresAgree"])
                document = next(d for d in record["documents"] if d["path"] == record["protocolFacts"]["document"])
                self.assertEqual(document["version"], ["*O"])
                self.assertEqual((document["publicationDate"], document["pageCount"]),
                                 ("2023-10-03", 164) if model == "S25FS512S" else ("2025-02-04", 189))
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
                self.assertEqual(record["status"], "fields-reviewed")

    def test_spansion_fs128s_fs256s_fs512s_configuration_and_timing_scope(self):
        for model, bulk_ms in (("S25FS128S", 180000), ("S25FS256S", 360000),
                               ("S25FS512S", 720000), ("S25FS128S Large Sectors", 180000),
                               ("S25FS128S Small Sectors", 180000)):
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(facts["configuration"]["pageBytesByCr3Bit4"], [256, 512])
                self.assertTrue(facts["configuration"]["cr3Bit3ReadOnlyVolatileCopy"])
                self.assertEqual(facts["configuration"]["sectorSizeSelectable"],
                                 model != "S25FS512S")
                self.assertEqual(facts["timing"]["registerWriteMaxMs"], 750)
                self.assertEqual(facts["timing"]["pageProgramMaxUsByBufferSize"], {"256": 2000, "512": 2000})
                self.assertEqual(facts["timing"]["bulkEraseMaxMs"], bulk_ms)
                self.assertTrue(facts["timing"]["bulkEraseNot100PercentTested"])
                supplement = facts["ddrSpeedOption"]
                self.assertEqual((supplement["orderingSpeedCode"], supplement["maxDdrClockHz"]),
                                 ("FA", 102000000))
                self.assertFalse(supplement["selectedForCatalogueEntry"])
                self.assertNotIn("geometry.pageBytes", record["reviewedFields"])
                self.assertIn("Configured page-buffer and erase architecture", record["remainingFields"])
        for model, identifier in (("S25FS128S Large Sectors", "0120180081"),
                                  ("S25FS128S Small Sectors", "0120180181")):
            self.assertEqual(self.chips[model]["idMatch"], [dict(value=identifier, mask="FFFFFFFFFF")])
            self.assertIn("Full-width catalogue ID representation", self.reviews[model]["remainingFields"])

    def test_spansion_fs_large_address_mode_and_register_transactions(self):
        models = ("S25FS128S", "S25FS256S", "S25FS512S",
                  "S25FS128S Large Sectors", "S25FS128S Small Sectors")
        for model in models:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                facts = record["protocolFacts"]
                addressing = facts["addressing"]
                self.assertEqual(addressing["register"], "CR2V")
                self.assertEqual(addressing["addressLengthMask"], "80")
                self.assertEqual(addressing["addressBytesByAl"], [3, 4])
                self.assertEqual(addressing["enter4ByteOpcode"], "B7")
                self.assertEqual(addressing["resetRestoresAddressLengthFrom"], "CR2NV[7]")
                self.assertEqual(facts["readAnyRegister"]["opcode"], "65")
                self.assertEqual(facts["readAnyRegister"]["dummyCycleSource"], "CR2V[3:0]")
                self.assertEqual(facts["readAnyRegister"]["registerAddresses"]["CR3V"], "00800004")
                self.assertTrue(facts["readAnyRegister"]["continuousReadRepeatsSameRegister"])
                self.assertEqual(facts["writeAnyRegister"]["opcode"], "71")
                self.assertEqual(facts["writeAnyRegister"]["enableOpcode"], "06")
                self.assertEqual(facts["writeAnyRegister"]["dataBytes"], 1)
                self.assertEqual(facts["reset"]["enableOpcode"], "66")
                self.assertEqual(facts["reset"]["opcode"], "99")
                self.assertEqual(facts["reset"]["legacyEnableSource"], "CR3V[0]")
                self.assertEqual(facts["deepPowerDown"]["enterOpcode"], "B9")
                self.assertEqual(facts["deepPowerDown"]["releaseOpcode"], "AB")
                self.assertFalse(facts["deepPowerDown"]["releaseReadsElectronicId"])
                self.assertNotIn("nor", chip)
                self.assertFalse(record["selectionSettings"]["programEraseExecutorConfigured"])
                self.assertIn("Read-array overview address-length value", record["remainingFields"])
                self.assertNotIn("Addressing and erase-command transactions", record["remainingFields"])

    def test_spansion_fs_large_parameter_and_uniform_erase_geometry(self):
        expected = (("S25FS128S", 65536, 256, 64),
                    ("S25FS256S", 65536, 512, 128),
                    ("S25FS512S", 262144, 256, 256),
                    ("S25FS128S Large Sectors", 65536, 256, 64),
                    ("S25FS128S Small Sectors", 65536, 256, 64))
        for model, physical_bytes, physical_count, erase256_count in expected:
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(facts["geometry"]["uniformPhysicalSectorBytes"], physical_bytes)
                self.assertEqual(facts["geometry"]["uniformPhysicalSectorCount"], physical_count)
                self.assertEqual(facts["geometry"]["uniform256KiBEraseUnitCount"], erase256_count)
                self.assertEqual(facts["geometry"]["hybridParameterSectorBytes"], 4096)
                self.assertEqual(facts["geometry"]["hybridParameterSectorCount"], 8)
                self.assertEqual(facts["parameterErase"]["fixed4ByteOpcode"], "21")
                self.assertTrue(facts["parameterErase"]["ignoredInUniformArchitecture"])
                self.assertFalse(facts["parameterErase"]["nonParameterAddressSetsEraseError"])
                self.assertEqual(facts["sectorErase"]["fixed4ByteOpcode"], "DC")
                self.assertTrue(facts["sectorErase"]["preservesOverlaidParameterSectors"])
                self.assertTrue(facts["bulkErase"]["skipsDybPpbProtectedSectors"])
                self.assertFalse(facts["bulkErase"]["setsEraseErrorForProtectedSectors"])
                self.assertEqual(facts["evaluateErase"]["opcode"], "D0")
                self.assertFalse(facts["evaluateErase"]["writeEnableRequired"])
                self.assertEqual(facts["pageProgram"]["pageBytesByCr3Bit4"], [256, 512])
                self.assertIn("Condensed 256-KiB sector address patterns", record["remainingFields"])
                self.assertIn("Configured page-buffer and erase architecture", record["remainingFields"])
                if model == "S25FS256S":
                    self.assertIn("Top-hybrid 224-KiB address range", record["remainingFields"])

    def test_holtek_lc128_lc256_manufacturer_guide_scope(self):
        for model, capacity in (("HT24LC128", 16384), ("HT24LC256", 32768)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["verifiedValues"]["geometry.capacityBytes"], capacity)
                self.assertEqual(record["verifiedValues"]["voltageMv.operatingRange"],
                                 dict(min=2200, max=5500))
                self.assertEqual(record["protocolFacts"]["guideClockRateHz"], 400000)
                self.assertEqual(record["protocolFacts"]["guideWriteSpeedAt2400MvMs"], 5)
                self.assertFalse(record["protocolFacts"]["writeSpeedIsExplicitMaximum"])
                self.assertFalse(record["selectionSettings"]["programEraseExecutorConfigured"])
                self.assertEqual(chip["clockHz"], 0)
                self.assertEqual(chip["idMatch"], [])
                self.assertNotIn("geometry.pageBytes", record["reviewedFields"])
                self.assertIn("Exact-model page-write and address transactions", record["remainingFields"])
                document = record["documents"][0]
                self.assertEqual(document["documentType"], "manufacturer-selection-guide")
                self.assertEqual((document["publicationDate"], document["pageCount"]),
                                 ("2014-05-30", 43))
                self.assertIn(26, document["pages"])
        self.assertEqual(self.chips["HT24LC128"]["geometry"]["pageBytes"], 0)
        self.assertEqual(self.chips["HT24LC256"]["geometry"]["pageBytes"], 64)

    def test_st_and_holtek_unconfirmed_names_retain_candidate_scope(self):
        for model, candidate in (("ST24C32", "M24C32"), ("ST24C64", "M24C64"),
                                  ("HT24128", "HT24LC128"), ("HT24L128", "HT24LC128"),
                                  ("HT24C128", "HT24LC128"), ("HT24C256", "HT24LC256")):
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["status"], "pending")
                self.assertEqual(record["reviewedFields"], [])
                self.assertFalse(record["candidateModelFacts"][candidate]["appliedToCatalog"])
                self.assertIn("Exact catalog model identity", record["remainingFields"])
                self.assertTrue(record["sourceAttempts"])
        self.assertEqual(self.reviews["ST24C32"]["documents"][0]["models"], ["M24C32", "M24C64"])
        self.assertEqual(self.reviews["ST24C64"]["documents"][0]["version"], ["July 1999"])

    def test_holtek_128_hxy_publication_keeps_manufacturer_scope(self):
        record = self.reviews["HT24LC128"]
        attempt = next(a for a in record["sourceAttempts"] if a.get("titleModel") == "AT24C128")
        self.assertEqual(attempt["bodyModelMention"], "HT24LC128")
        self.assertFalse(attempt["appliedToCatalog"])
        self.assertFalse(attempt["versionSpecified"])
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(self.chips["HT24LC128"]["geometry"]["pageBytes"], 0)
        self.assertTrue(all(d["path"] != attempt["savedFile"] for d in record["documents"]))
        index = json.loads((ROOT / "datasheets/document-review.json").read_text(encoding="utf-8"))
        source = next(d for d in index if d["path"] == attempt["savedFile"])
        self.assertEqual((source["pageCount"], source["role"]), (11, "excluded"))

    def test_holtek_64_rev170_two_word_addresses_and_page_operations(self):
        chip, record = self.chips["HT24LC64"], self.reviews["HT24LC64"]
        facts = record["protocolFacts"]
        self.assertEqual(record["status"], "reviewed")
        self.assertEqual(record["remainingFields"], [])
        self.assertEqual(facts["publicationVersion"], "1.70")
        self.assertEqual(facts["addressing"]["wordAddressBytes"], 2)
        self.assertEqual(facts["addressing"]["wordAddressBits"], 13)
        self.assertEqual(facts["addressing"]["firstWordAddressDontCareBits"], 3)
        self.assertEqual(facts["write"]["pageWriteBytes"], 32)
        self.assertEqual(facts["write"]["pageCounterBits"], 5)
        self.assertTrue(facts["write"]["wrapsWithinPage"])
        self.assertTrue(facts["write"]["ackPolling"])
        self.assertEqual(facts["read"]["sequentialReadBoundaryBytes"], 8192)
        self.assertEqual(facts["writeProtection"]["wpHighProtectedBytes"], 8192)
        self.assertTrue(facts["writeProtection"]["wpFloatingAllowsWrites"])
        self.assertEqual(chip["geometry"], {"capacityBytes": 8192, "pageBytes": 32})
        self.assertNotIn("i2cRead", chip)

    def test_holtek_64_rev170_timing_conditions_cover_selected_supply(self):
        chip, record = self.chips["HT24LC64"], self.reviews["HT24LC64"]
        facts = record["protocolFacts"]
        self.assertEqual(facts["writeCycleMaxMs"], 5)
        self.assertEqual(facts["maxClockHzBySupply"],
                         [{"minMv": 1800, "maxMv": 5000, "maxClockHz": 400000},
                          {"minMv": 2500, "maxMv": 5000, "maxClockHz": 1000000}])
        self.assertEqual(record["verifiedValues"]["voltageOperatingRangeMv"]["value"],
                         {"min": 1800, "max": 5500})
        self.assertEqual(chip["voltageMv"]["selected"], 5000)
        self.assertTrue(record["hostSettings"]["selectedSupplyCoveredByTimingTable"])
        self.assertFalse(record["hostSettings"]["hostClockConfigured"])
        self.assertFalse(record["hostSettings"]["i2cExecutorConfigured"])
        document = next(d for d in record["documents"] if d["path"] == facts["document"])
        self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                         ("1.70", "2020-07-08", 10))

    def test_microchip_1024_identity_candidates_preserve_exact_model_scope(self):
        for model in ("24AA1024", "24FC1024", "24LC1024", "MIC24AA1024"):
            with self.subTest(model=model):
                record = self.reviews[model]
                research = record["identityResearch"]
                self.assertEqual(record["status"], "pending")
                self.assertFalse(record.get("verifiedValues"))
                self.assertFalse(research["appliedToCatalog"])
                self.assertFalse(research["catalogModelSpecifiedInSelectionTable"])
                self.assertEqual(research["catalogModelPrintedInAutomotiveDeviceRows"],
                                 model in ("24FC1024", "24LC1024"))
                self.assertFalse(research["deviceRowAndExampleNamingConsistent"])
                document = next(d for d in record["documents"] if d["path"] == research["document"])
                self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                                 ("M", "2021-11", 31))
                self.assertEqual(document["modelScope"], ["24AA1025", "24LC1025", "24FC1025"])
                self.assertEqual(self.chips[model]["geometry"]["capacityBytes"], 131072)

    def test_macronix_1005c_4005c_exact_status_and_missing_sector_limits(self):
        for model, bits, capacity, writable, chip_ms in (
            ("MX25L1005C", ["WIP", "WEL", "BP0", "BP1", "", "", "", "SRWD"], 131072, "8C", 2000),
            ("MX25L4005C", ["WIP", "WEL", "BP0", "BP1", "BP2", "", "", "SRWD"], 524288, "9C", 7500),
        ):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["geometry"], {"capacityBytes": capacity, "pageBytes": 256})
                self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"], bits)
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
                self.assertEqual(record["protocolFacts"]["statusAccess"]["sr1WritableMask"], writable)
                self.assertEqual(record["protocolFacts"]["statusWrite"]["dataBytes"], 1)
                self.assertEqual(record["protocolFacts"]["erase"]["blockOpcodes"], ["52", "D8"])
                self.assertEqual(record["protocolFacts"]["erase"]["blockBytes"], 65536)
                timing = record["protocolFacts"]["timing"]
                self.assertEqual(timing["sector4KiBEraseTypicalMs"], 60)
                self.assertFalse(timing["sector4KiBEraseMaximumSpecified"])
                self.assertNotIn("sector4KiBEraseMaxMs", timing)
                self.assertEqual(timing["chipEraseMaxMs"], chip_ms)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], chip["statusRegisters"])

    def test_macronix_1005_4005_combined_members_have_exact_c_sources(self):
        for model, member in (("MX25L1005(C)/MX25L1006E", "MX25L1005C"),
                              ("MX25L4005(A/C)/MX25L4006E", "MX25L4005C")):
            with self.subTest(model=model):
                record, chip = self.reviews[model], self.chips[model]
                self.assertEqual(record["unconfirmedComponents"], [])
                self.assertIn(member, record["verifiedValues"]["modelComponents"])
                self.assertEqual(record["modelVariantFacts"][member]["document"],
                                 self.reviews[member]["documents"][0]["path"])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(chip["statusRegisters"]["registers"][0]["bits"],
                                 self.chips[member]["statusRegisters"]["registers"][0]["bits"])
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [])
                self.assertFalse(record["selectionSettings"]["programEraseExecutorConfigured"])
                for variant in record["verifiedValues"]["statusRegisters.variantLayouts"].values():
                    self.assertEqual(variant["value"], chip["statusRegisters"]["registers"][0]["bits"])
                self.assertTrue(all(d.get("publicationNumber") and d.get("publicationDate")
                                    for d in record["documents"]))

    def test_macronix_3233f_6435e_6473f_configuration_reads_and_storage(self):
        for model in ("MX25L3233F", "MX25L6435E", "MX25L6473F"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                registers = chip["statusRegisters"]["registers"]
                self.assertEqual([r["readCommand"] for r in registers], ["05", "15"])
                expected = (["", "", "", "TB(OTP)", "", "", "", "DC"]
                            if model == "MX25L6435E"
                            else ["ODS", "", "", "TB(OTP)", "", "", "DC", ""])
                self.assertEqual(registers[1]["bits"], expected)
                self.assertEqual((registers[0]["editableMask"], registers[0]["readOnlyMask"]), ("3C", "C3"))
                self.assertEqual((registers[1]["editableMask"], registers[1]["readOnlyMask"]), ("00", "FF"))
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"],
                                 chip["statusRegisters"])
                self.assertEqual(record["protocolFacts"]["statusAccess"]["crOtpMask"], "08")
                self.assertEqual(record["protocolFacts"]["statusRead"]["opcodes"], ["05", "15"])
                self.assertEqual(record["protocolFacts"]["statusRead"]["dummyBytes"], 0)
                self.assertEqual(record["protocolFacts"]["statusWrite"]["documentedDataBytes"], [2])
                self.assertFalse(record["protocolFacts"]["statusWrite"]["singleByteAcceptanceResolved"])
                self.assertEqual(record["protocolFacts"]["statusWrite"]["maxClockHz"],
                                 104000000 if model == "MX25L6435E" else 133000000)
                self.assertEqual(chip["statusRegisters"]["writeCommands"], [dict(command="01", registers=[0, 1])])
                self.assertEqual(record["status"], "fields-reviewed")
        self.assertTrue(self.reviews["MX25L6473F"]["protocolFacts"]["statusAccess"]["qePermanentlyOne"])
        self.assertEqual(self.reviews["MX25L6473F"]["protocolFacts"]["statusAccess"]["sr1WritableMask"], "3C")

    def test_macronix_3233f_6435e_6473f_program_erase_time_limits(self):
        for model, page_us, block32_ms, block64_ms, chip_ms in (
            ("MX25L3233F", 1200, 600, 1000, 30000),
            ("MX25L6435E", 3000, 1600, 2000, 80000),
            ("MX25L6473F", 1200, 600, 1000, 60000),
        ):
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                timing = facts["timing"]
                self.assertEqual(timing["statusWriteMaxMs"], 40)
                self.assertEqual(timing["pageProgramMaxUs"], page_us)
                self.assertEqual(timing["sector4KiBEraseMaxMs"], 200)
                self.assertEqual(timing["block32KiBEraseMaxMs"], block32_ms)
                self.assertEqual(timing["block64KiBEraseMaxMs"], block64_ms)
                self.assertEqual(timing["chipEraseMaxMs"], chip_ms)
                self.assertEqual(facts["pageProgram"]["addressBytes"], 3)
                self.assertEqual(facts["pageProgram"]["pageBytes"], 256)
                self.assertEqual(facts["erase"]["opcodesByBytes"],
                                 {"4096": "20", "32768": "52", "65536": "D8"})
                self.assertEqual(facts["reset"]["enableOpcode"], "66")
                self.assertEqual(facts["reset"]["opcode"], "99")
                self.assertFalse(record["selectionSettings"]["programEraseExecutorConfigured"])
                self.assertEqual(self.chips[model]["voltageMv"]["selected"], 0)

    def test_spansion_fl128s_fl256s_register_layout_and_ordering_options(self):
        models = [m for m in self.chips if m.startswith(("S25FL128S", "S25FL256S"))]
        self.assertEqual(len(models), 9)
        for model in models:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual(status["registers"][1]["bits"][4], "DNU(OTP)")
                self.assertEqual(status["registers"][2]["bits"], ["PS", "ES", "", "", "", "", "", ""])
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual(status["protocol"], "datasheet-only")
                self.assertTrue(all(r["editableMask"] == "00" and r["readOnlyMask"] == "FF"
                                    for r in status["registers"]))
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
                self.assertEqual(record["protocolFacts"]["ordering"]["pageBytesBySectorType"], [256, 512])
                self.assertEqual(record["protocolFacts"]["ordering"]["sectorBytesBySectorType"], [65536, 262144])
        for model, page_bytes, sector_type in (("S25FL128S......0", 256, 0),
                                                ("S25FL128S......1", 512, 1),
                                                ("S25FL256S......0", 256, 0)):
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["verifiedValues"]["geometry.pageBytes"], page_bytes)
                self.assertEqual(record["selectionSettings"]["orderingSectorType"], sector_type)
        self.assertEqual(self.chips["S25FL128S......1"]["statusRegisters"]["registers"][1]["bits"][2], "")

    def test_spansion_fl128s_fl256s_frames_addressing_and_conditional_limits(self):
        for model in [m for m in self.reviews if m.startswith(("S25FL128S", "S25FL256S"))]:
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual(facts["statusWrite"]["dataBytesByQuad"], [[1, 2], [2]])
                self.assertEqual(facts["statusWrite"]["registerOrder"], ["SR1", "CR1"])
                self.assertEqual(facts["statusRead"]["maxClockHz"], 133000000)
                self.assertEqual(facts["addressing"]["register"], "BAR")
                self.assertEqual(facts["addressing"]["writeOpcode"], "17")
                self.assertFalse(facts["addressing"]["writeEnableRequired"])
                self.assertEqual(facts["bankRegisterAccess"]["opcode"], "B9")
                self.assertFalse(facts["bankRegisterAccess"]["deepPowerDownSupported"])
                self.assertEqual(facts["pageProgram"]["fixed4ByteOpcode"], "12")
                self.assertEqual(facts["sectorErase"]["fixed4ByteOpcode"], "DC")
                self.assertEqual(facts["reset"]["opcode"], "F0")
                timing = facts["timing"]
                self.assertEqual(timing["registerWriteMaxMs"], 500)
                self.assertEqual(timing["pageProgramMaxUsByBufferSize"], {"256": 750, "512": 750})
                self.assertEqual(timing["physicalSectorEraseMaxMs"], 650)
                self.assertEqual(timing["logical64KiBParameterEraseMaxMs"], 10400)
                self.assertEqual(timing["logical256KiBEraseMaxMs"], 2600)
                self.assertEqual(timing["bulkEraseMaxMs"], 165000 if model.startswith("S25FL128S") else 330000)
                self.assertEqual(timing["maximumConditionTemperatureC"], 90)
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
                self.assertEqual(record["status"], "fields-reviewed")
                document = next(d for d in record["documents"] if d["path"] == facts["document"])
                self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                                 (["*T"], "2025-04-21", 165))

    def test_spansion_fl128s_extended_catalog_ids_remain_unverified(self):
        for model, identifier in (("S25FL128S_UL Uniform 128 kB Sectors", "0120180080"),
                                  ("S25FL128S_US Uniform 64 kB Sectors", "0120180180")):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFFFFFF")])
                self.assertNotIn("idMatch.value", record["reviewedFields"])
                self.assertNotIn("idMatch.value", record["verifiedValues"])
                self.assertIn("Full-width catalogue ID representation", record["remainingFields"])
                self.assertEqual(record["protocolFacts"]["readId"]["architectureByteIndex"], 4)
                self.assertEqual(record["protocolFacts"]["readId"]["familyByteIndex"], 5)
                self.assertEqual(record["protocolFacts"]["readId"]["lengthByteHexOptions"], ["4D", "00"])
                self.assertFalse(record["protocolFacts"]["readId"]["catalogFullWidthVerified"])
                self.assertIn("Page-wrap address bits in 256-byte mode", record["remainingFields"])

    def test_spansion_fs064s_reads_volatile_registers_and_otp_shadows(self):
        chip, record = self.chips["S25FS064S"], self.reviews["S25FS064S"]
        status = chip["statusRegisters"]
        self.assertEqual([r["name"] for r in status["registers"]], ["SR1V", "CR1V", "SR2V"])
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "07"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["FREEZE", "QUAD", "TBPARM", "BPNV", "", "TBPROT", "", ""])
        self.assertEqual(status["registers"][2]["bits"],
                         ["PS", "ES", "ESTAT", "", "", "", "", ""])
        self.assertTrue(all((r["editableMask"], r["readOnlyMask"], r["oneTimeMask"]) ==
                            ("00", "FF", "00") for r in status["registers"]))
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(status["protocol"], "datasheet-only")
        self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
        access = record["protocolFacts"]["statusAccess"]
        self.assertEqual(access["cr1VolatileShadowMask"], "2C")
        self.assertEqual(access["cr1NonvolatileOtpMask"], "2C")
        self.assertFalse(access["softwareResetClearsFreeze"])
        self.assertEqual(access["eraseStatusRequiresPrecedingOpcode"], "D0")
        self.assertFalse(access["eraseStatusValidDuringSuspend"])

    def test_spansion_fs064s_configuration_commands_and_algorithm_limits(self):
        chip, record = self.chips["S25FS064S"], self.reviews["S25FS064S"]
        facts = record["protocolFacts"]
        self.assertEqual(chip["idMatch"], [dict(value="010217", mask="FFFFFF")])
        self.assertEqual(chip["geometry"], dict(capacityBytes=8388608, pageBytes=256))
        configuration = facts["configuration"]
        self.assertEqual(configuration["pageBytesByCr3Bit4"], [256, 512])
        self.assertEqual(configuration["eraseBytesByCr3Bit1"], [65536, 262144])
        self.assertTrue(configuration["cr3Bit3ReadOnlyVolatileCopy"])
        self.assertEqual(facts["statusRead"]["qpiUnsupportedOpcodes"], ["07", "35"])
        self.assertEqual(facts["readAnyRegister"]["dummyCyclesRegister"], "CR2V[3:0]")
        self.assertFalse(facts["readAnyRegister"]["addressAutoIncrement"])
        self.assertEqual(facts["addressing"]["enter4ByteOpcode"], "B7")
        self.assertEqual(facts["pageProgram"]["fixed4ByteOpcode"], "12")
        self.assertEqual(facts["parameterErase"]["fixed4ByteOpcode"], "21")
        self.assertTrue(facts["parameterErase"]["ignoredWhenCr3Bit3One"])
        self.assertEqual(facts["sectorErase"]["fixed4ByteOpcode"], "DC")
        self.assertTrue(facts["sectorErase"]["preservesOverlaidParameterSectors"])
        self.assertTrue(facts["bulkErase"]["skipsDybPpbProtectedSectors"])
        self.assertEqual(facts["timing"]["registerWriteMaxMs"], 750)
        self.assertEqual(facts["timing"]["pageProgramMaxUsByBufferSize"], {"256": 2000, "512": 2000})
        self.assertEqual(facts["timing"]["physicalSectorEraseMaxMs"], 725)
        self.assertEqual(facts["timing"]["logical256KiBEraseMaxMs"], 2900)
        self.assertEqual(facts["timing"]["bulkEraseMaxMs"], 94000)
        self.assertEqual(facts["reset"]["enableOpcode"], "66")
        self.assertEqual(facts["reset"]["opcode"], "99")
        self.assertEqual(facts["deepPowerDown"]["opcode"], "B9")
        self.assertFalse(record["verification"]["programEraseExecutorConfigured"])

    def test_spansion_fs064s_exact_publication_and_unresolved_frames(self):
        record = self.reviews["S25FS064S"]
        document = next(d for d in record["documents"] if d["path"] == record["protocolFacts"]["document"])
        self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                         (["*I"], "2023-06-08", 181))
        self.assertTrue(document["url"].startswith("https://www.infineon.cn/"))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertIn("WRR data length and figure register sequence", record["remainingFields"])
        self.assertIn("B7h QPI support", record["remainingFields"])
        self.assertIn("Configured page-buffer and erase architecture", record["remainingFields"])
        self.assertEqual(record["protocolFacts"]["statusWrite"]["dataBytesByText"], [1, 2])
        self.assertEqual(record["protocolFacts"]["statusWrite"]["registerOrderByFigure"],
                         ["SR1", "CR1", "CR2", "CR3"])
        self.assertFalse(record["protocolFacts"]["statusWrite"]["frameLengthResolved"])
        self.assertFalse(record["protocolFacts"]["addressing"]["b7QpiSupportResolved"])
        self.assertNotIn("geometry.pageBytes", record["reviewedFields"])
        self.assertNotIn("geometry.pageBytes", record["verifiedValues"])


    def test_macronix_32_64_mbit_configuration_and_security_read_frames(self):
        models = ("MX25L3235E", "MX25L3239E", "MX25L3273E", "MX25L3273F",
                  "MX25L6439E", "MX25L6473E", "MX25L6475E")
        for model in models:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                registers = chip["statusRegisters"]["registers"]
                self.assertEqual([r["name"] for r in registers], ["SR1", "CR", "Security"])
                self.assertEqual([r["readCommand"] for r in registers], ["05", "15", "2B"])
                self.assertTrue(all((r["readLength"], r["readByteIndex"]) == (1, 0)
                                    for r in registers))
                configured = model != "MX25L3273F"
                self.assertEqual((registers[0]["readOnlyMask"], registers[0]["editableMask"],
                                  registers[0]["oneTimeMask"]),
                                 ("C3", "3C", "00") if configured else ("FF", "00", "00"))
                self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"]) ==
                                    ("FF", "00", "00") for r in registers[1:]))
                self.assertEqual(chip["statusRegisters"]["writeCommands"],
                                 [dict(command="01", registers=[0, 1])] if configured else [])
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"],
                                 chip["statusRegisters"])
                read = record["protocolFacts"]["statusRead"]
                self.assertEqual((read["addressBytes"], read["dummyBytes"],
                                  read["firstResponseBytes"]), (0, 0, 1))
                self.assertEqual(read["continuousReadOpcodes"], ["05", "2B"])
                self.assertEqual(record["protocolFacts"]["statusAccess"]["crOtpMask"], "08")
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertFalse(record["protocolFacts"]["statusWrite"]["singleByteAcceptanceResolved"])
                self.assertEqual(record["protocolFacts"]["statusWrite"]["documentedDataBytes"], [2])
        for model, required in (("MX25L3235E", True), ("MX25L3239E", False),
                                ("MX25L3273E", True), ("MX25L3273F", True),
                                ("MX25L6439E", False), ("MX25L6473E", True),
                                ("MX25L6475E", True)):
            lock = self.reviews[model]["protocolFacts"]["securityLock"]
            self.assertEqual((lock["opcode"], lock["dataBytes"], lock["setsBit"]), ("2F", 0, 1))
            self.assertEqual(lock["writeEnableRequired"], required)
        self.assertEqual(self.chips["MX25L3273F"]["statusRegisters"]["registers"][1]["bits"],
                         ["ODS", "", "", "TB", "", "", "DC", ""])
        self.assertEqual(self.chips["MX25L3273F"]["statusRegisters"]["registers"][2]["bits"],
                         ["Secured OTP", "LDSO", "PSB", "ESB", "", "P_FAIL", "E_FAIL", ""])
        self.assertEqual(self.chips["MX25L3239E"]["statusRegisters"]["registers"][2]["bits"],
                         ["Secured OTP", "LDSO", "PSB", "ESB", "", "P_FAIL", "E_FAIL", "WPSEL"])

    def test_macronix_32_64_mbit_individual_algorithm_maximum_times(self):
        for model, page_us, block32_ms, block64_ms, chip_ms, timing_page in (
                ("MX25L3235E", 3000, 1600, 2000, 50000, 80),
                ("MX25L3239E", 3000, 1600, 2000, 50000, 85),
                ("MX25L3273E", 3000, 1600, 2000, 50000, 76),
                ("MX25L3273F", 1200, 600, 1000, 30000, 71),
                ("MX25L6439E", 3000, 1600, 2000, 80000, 82),
                ("MX25L6473E", 3000, 1600, 2000, 80000, 78),
                ("MX25L6475E", 3000, 1600, 2000, 80000, 80)):
            with self.subTest(model=model):
                record = self.reviews[model]
                facts, timing = record["protocolFacts"], record["protocolFacts"]["timing"]
                self.assertEqual((timing["statusWriteMaxMs"], timing["pageProgramMaxUs"],
                                  timing["byteProgramMaxUs"]), (40, page_us, 50))
                self.assertEqual((timing["sector4KiBEraseMaxMs"], timing["block32KiBEraseMaxMs"],
                                  timing["block64KiBEraseMaxMs"], timing["chipEraseMaxMs"]),
                                 (200, block32_ms, block64_ms, chip_ms))
                self.assertEqual(timing["pages"], [timing_page])
                self.assertEqual(timing["maximumCondition"],
                                 dict(temperatureC=85, supplyMv=2650 if model.endswith("3273F") else 2700))
                self.assertEqual(facts["erase"]["opcodesByBytes"],
                                 {"4096": "20", "32768": "52", "65536": "D8"})
                self.assertEqual(facts["erase"]["chipEraseOpcodes"], ["60", "C7"])
                self.assertEqual((facts["pageProgram"]["opcode"], facts["pageProgram"]["addressBytes"],
                                  facts["pageProgram"]["pageBytes"]), ("02", 3, 256))
                self.assertTrue(facts["pageProgram"]["wrapsWithinPage"])
                self.assertEqual((facts["reset"]["enableOpcode"], facts["reset"]["opcode"]), ("66", "99"))
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
                self.assertEqual(facts["statusWrite"]["maxClockHz"],
                                 133000000 if model.endswith("3273F") else 104000000)
        self.assertEqual(self.reviews["MX25L3273F"]["protocolFacts"]["erase"]["protectionModes"],
                         ["BP[3:0]"])
        self.assertEqual(self.reviews["MX25L6473E"]["protocolFacts"]["erase"]["protectionModes"],
                         ["BP[3:0]", "individual lock"])

    def test_macronix_1675e_3275e_exact_sources_and_status_layouts(self):
        for model, number, revision, date, count, reads in (
                ("MX25L1675E", "PM1850", "1.0", "2012-07-05", 62, ["05", "2B"]),
                ("MX25L3275E", "PM1830", "1.1", "2012-09-24", 87, ["05", "15", "2B"])):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                document = next(doc for doc in record["documents"]
                                if doc.get("publicationNumber") == number)
                self.assertEqual((document["publicationNumber"], document["version"],
                                  document["publicationDate"], document["pageCount"]),
                                 (number, revision, date, count))
                self.assertEqual(record["status"], "fields-reviewed")
                status = chip["statusRegisters"]
                self.assertEqual(status["model"], model)
                configured = model == "MX25L3275E"
                self.assertEqual(status["protocol"], "catalog-status-v1" if configured else "datasheet-only")
                self.assertEqual([r["readCommand"] for r in status["registers"]], reads)
                self.assertEqual(status["registers"][0]["bits"],
                                 ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "QE", "SRWD"])
                self.assertEqual(status["writeCommands"], [dict(command="01", registers=[0, 1])] if configured else [])
                self.assertEqual((status["registers"][0]["readOnlyMask"], status["registers"][0]["editableMask"]),
                                 ("C3", "3C") if configured else ("FF", "00"))
                self.assertTrue(all((r["readOnlyMask"], r["editableMask"]) == ("FF", "00")
                                    for r in status["registers"][1:]))
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
                self.assertEqual(record["protocolFacts"]["statusAccess"]["qeFactoryDefault"], 1)
                self.assertEqual(record["verification"]["statusEditorConfigured"], configured)
        first = self.reviews["MX25L1675E"]["protocolFacts"]
        self.assertEqual(first["statusWrite"]["dataBytesByCommandTable"], [1])
        self.assertEqual(first["statusWrite"]["dataBytesByFigure"], [2])
        self.assertFalse(first["statusWrite"]["frameLengthResolved"])
        self.assertFalse(first["statusWrite"]["configurationRegisterDefined"])
        self.assertNotIn("verifiedWrsrDataByteCounts", first)
        self.assertEqual(first["securedOtp"]["bytes"], 64)
        self.assertEqual(first["erase"]["opcodesByBytes"], {"4096": "20", "65536": "D8"})
        self.assertEqual(first["pageProgram"]["maxClockHz"], 86000000)
        self.assertEqual(first["timing"]["statusWriteMaxMs"], 100)
        self.assertEqual(first["timing"]["chipEraseMaxMs"], 30000)
        second = self.reviews["MX25L3275E"]["protocolFacts"]
        self.assertEqual(second["statusWrite"]["documentedDataBytes"], [2])
        self.assertFalse(second["statusWrite"]["singleByteAcceptanceResolved"])
        self.assertEqual(second["securedOtp"]["bytes"], 512)
        self.assertEqual(second["timing"]["statusWriteMaxMs"], 40)
        self.assertEqual(second["timing"]["block32KiBEraseMaxMs"], 2000)
        self.assertEqual(second["timing"]["chipEraseMaxMs"], 50000)
        for facts in (first, second):
            self.assertEqual(facts["timing"]["sector4KiBEraseMaxMs"], 300)
            self.assertEqual(facts["timing"]["pageProgramMaxUs"], 5000)
            self.assertEqual(facts["timing"]["byteProgramMaxUs"], 300)

    def test_macronix_8075e_application_note_scope(self):
        chip, record = self.chips["MX25L8075E"], self.reviews["MX25L8075E"]
        self.assertEqual(record["status"], "fields-reviewed")
        document, = record["documents"]
        self.assertEqual((document["publicationNumber"], document["version"], document["pageCount"]),
                         ("AN-0218", "01", 8))
        self.assertEqual(record["verifiedValues"]["geometry.capacityBytes"]["value"], 1048576)
        self.assertEqual(record["verifiedValues"]["securedOtpBytes"]["value"], 512)
        self.assertEqual(record["identityResearch"]["referencedDatasheetVersion"], "1.1")
        self.assertEqual(record["identityResearch"]["referencedDatasheetDate"], "2012-11-30")
        self.assertFalse(record["identityResearch"]["standaloneDatasheetObtained"])
        self.assertNotIn("idMatch", record["reviewedFields"])
        self.assertNotIn("statusRegisters.layout", record["verifiedValues"])
        self.assertEqual(chip["idMatch"], [dict(value="C22014", mask="FFFFFF")])
        self.assertEqual(chip["voltageMv"]["selected"], 0)

    def test_zetta_q64_ba4017_publication_and_ordering_scope(self):
        for model in ("ZD25Q64", "ZD25Q64A"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                document = record["documents"][0]
                self.assertEqual((document["version"], document["publicationDate"],
                                  document["pageCount"]), ("A", "2017-07-14", 42))
                self.assertEqual(document["model"], "ZD25Q64")
                self.assertEqual(record["identityResearch"]["partVersionCodes"]["A"], "A Version")
                self.assertTrue(record["identityResearch"]["catalogIdMatchesThisPublication"])
                self.assertEqual(chip["geometry"], dict(capacityBytes=8388608, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value="BA4017", mask="FFFFFF")])
                self.assertEqual(record["verifiedValues"]["readId.transaction"]["value"],
                                 dict(opcode="9F", addressBytes=0, dummyBytes=0,
                                      responseHex="BA4017"))
                candidate = record["candidateModelFacts"]["ZD25Q64-2016-publication"]
                self.assertEqual(candidate["facts"]["jedecId"], "BABA17")
                self.assertFalse(candidate["appliedToCatalog"])
                self.assertFalse(record["candidateModelFacts"]["ZD25Q64B"]["appliedToCatalog"])
                self.assertEqual(record["documents"][1]["publicationDate"], "2016-04-19")

    def test_zetta_q64_status_registers_and_write_frames(self):
        for model in ("ZD25Q64", "ZD25Q64A"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual((status["source"], status["model"], status["match"],
                                  status["protocol"]), ("Datasheet", model, "model", "datasheet-only"))
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
                self.assertEqual(status["registers"][0]["bits"],
                                 ["BUSY", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", "SRP0"])
                self.assertEqual(status["registers"][1]["bits"],
                                 ["SRP1", "QE", "", "", "", "", "CMP", ""])
                self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"]) ==
                                    ("FF", "00", "00") for r in status["registers"]))
                self.assertEqual(status["writeCommands"], [])
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
                facts = record["protocolFacts"]
                self.assertFalse(facts["statusAccess"]["lockBitDefined"])
                self.assertFalse(facts["statusAccess"]["suspendBitDefined"])
                self.assertEqual(facts["statusAccess"]["sr2ReservedMask"], "BC")
                self.assertEqual(facts["statusWrite"]["acceptedDataBytes"], [1, 2])
                self.assertTrue(facts["statusWrite"]["singleByteAcceptanceResolved"])
                self.assertEqual(facts["statusWrite"]["volatileWriteEnable"], "50")
                self.assertFalse(facts["statusWrite"]["volatileEnableSetsWel"])
                self.assertFalse(record["verification"]["statusEditorConfigured"])

    def test_zetta_q64_operation_limits_and_unresolved_document_fields(self):
        for model in ("ZD25Q64", "ZD25Q64A"):
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                self.assertEqual((facts["read"]["maxClockHz"], facts["fastRead"]["maxClockHz"]),
                                 (50000000, 108000000))
                self.assertEqual(facts["readId"]["maxClockHz"], 50000000)
                self.assertEqual(facts["statusRead"]["maxClockHz"], 50000000)
                self.assertEqual(facts["pageProgram"]["maxTimeUs"], 4000)
                self.assertEqual(facts["erase"]["opcodesByBytes"],
                                 {"4096": "20", "32768": "52", "65536": "D8"})
                self.assertEqual(facts["erase"]["maxTimeUsByBytes"],
                                 {"4096": 2000000, "65536": 3000000})
                self.assertNotIn("32768", facts["erase"]["maxTimeUsByBytes"])
                self.assertEqual(facts["uniqueId"]["availability"], "special order only")
                self.assertEqual(facts["reset"]["maxTimeUs"], 30)
                self.assertEqual(self.chips[model]["voltageMv"]["selected"], 0)
                self.assertTrue(any("32 KiB" in field for field in record["remainingFields"]))
                discrepancy = record["documentDiscrepancies"][0]
                self.assertEqual((discrepancy["orderingTableMbit"],
                                  discrepancy["titleAndGeometryMbit"]), (16, 64))
                for image in [discrepancy["image"]] + facts["statusAccess"]["visualReviewImages"]:
                    self.assertTrue((ROOT / image).is_file())
                    self.assertLess((ROOT / image).stat().st_size, 1024 * 1024)

    def test_zetta_q256_publication_geometry_and_identification_scope(self):
        chip, record = self.chips["ZD25Q256"], self.reviews["ZD25Q256"]
        document, = record["documents"]
        self.assertEqual((document["version"], document["publicationDate"],
                          document["pageCount"]), ("1.0", "2023-12-01", 131))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(record["verifiedValues"]["geometry.capacityBytes"]["value"], 33554432)
        self.assertEqual(record["verifiedValues"]["geometry.pageBytes"]["value"], 256)
        self.assertEqual(record["verifiedValues"]["voltageOperatingRangeMv"]["value"],
                         dict(min=2700, max=3600))
        self.assertEqual(chip["idMatch"], [dict(value="BA4019", mask="FFFFFF")])
        identity = record["identityResearch"]
        self.assertEqual(identity["officialDirectoryModel"], "ZD25Q256A")
        self.assertEqual(identity["documentJedecId"], "EF4019")
        self.assertFalse(identity["catalogIdMatchesThisPublication"])
        self.assertFalse(identity["statusDefinitionAppliedToCatalog"])
        self.assertNotIn("idMatch", record["reviewedFields"])
        self.assertNotIn("statusRegisters.layout", record["verifiedValues"])
        self.assertEqual(chip["statusRegisters"]["source"], "NeoProgrammer 2.2.0.10")
        self.assertEqual(len(chip["statusRegisters"]["registers"]), 2)

    def test_zetta_q256_unapplied_publication_status_and_operation_facts(self):
        candidate = self.reviews["ZD25Q256"]["candidateModelFacts"]["ZD25Q256-Rev1.0-publication"]
        self.assertFalse(candidate["appliedToCatalog"])
        facts = candidate["facts"]
        self.assertEqual(facts["jedecId"], "EF4019")
        self.assertEqual([r["readCommand"] for r in facts["registers"]], ["05", "35", "15"])
        self.assertEqual(facts["registers"][2]["bits"],
                         ["ADS", "ADP", "WPS", "", "", "DRV0", "DRV1", "HOLD/RST"])
        self.assertEqual(facts["statusWrite"]["opcode01AcceptedDataBytes"], [1, 2])
        self.assertFalse(facts["statusWrite"]["adsWritableResolved"])
        self.assertFalse(facts["statusWrite"]["wpsWriteTransactionResolved"])
        self.assertEqual(facts["statusWrite"]["sr3OtpMask"], "04")
        self.assertEqual(facts["maxTimeUs"]["pageProgram"], 2400)
        self.assertEqual(facts["maxTimeUs"]["block32KiBErase"], 1600000)
        self.assertEqual(facts["maxTimeUs"]["block64KiBErase"], 2000000)
        self.assertEqual(facts["maxTimeUs"]["chipErase"], 120000000)
        self.assertEqual(facts["clockLimits"]["read03_13_E2MaxClockHz"], 55000000)
        self.assertEqual(facts["addressing"]["dedicated4ByteEraseOpcodesByBytes"],
                         {"4096": "21", "32768": "5C", "65536": "DC"})
        self.assertFalse(facts["suspend"]["statusPositionsResolved"])

    def test_zetta_q256_unresolved_fields_and_official_source_attempts(self):
        record = self.reviews["ZD25Q256"]
        self.assertTrue(any("EF4019" in field for field in record["remainingFields"]))
        self.assertTrue(any("WPS" in field for field in record["remainingFields"]))
        self.assertTrue(any("CMP" in field for field in record["remainingFields"]))
        self.assertTrue(any("2.9-3.0 V" in field for field in record["remainingFields"]))
        self.assertTrue(any("404" in attempt["result"] for attempt in record["sourceAttempts"]))
        self.assertTrue(any("Retrieved 131-page" in attempt["result"]
                            for attempt in record["sourceAttempts"]))
        discrepancy = record["documentDiscrepancies"][0]
        self.assertEqual((discrepancy["documentValue"], discrepancy["catalogValue"]), ("EF", "BA"))
        for page in (13, 26, 122, 123):
            image = ROOT / f"datasheets/zetta/ZD25Q256-Rev1.0-page{page}.jpg"
            self.assertTrue(image.is_file())
            self.assertLess(image.stat().st_size, 1024 * 1024)
        source = json.loads((ROOT / "datasheets/zetta/source-directory-2026-12-17.json").read_text(
            encoding="utf-8"))
        self.assertFalse(source["zd25q256Research"]["deviceSpecificFactsApplied"])
        self.assertEqual(self.chips["ZD25Q256"]["voltageMv"]["selected"], 0)

    def test_zetta_qseries_exact_density_publications_and_part_versions(self):
        for model, version, date, count, identifier, capacity in (
                ("ZD25Q40A", "A0", "2016-09-13", 43, "BA4013", 524288),
                ("ZD25Q16A", "A0", "2017-06-05", 43, "BA4015", 2097152),
                ("ZD25Q32A", "A", "2017-09-14", 42, "BA4016", 4194304),
                ("ZD25LQ64A", "A", "2018-07-14", 57, "BA4317", 8388608)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                document, = record["documents"]
                self.assertEqual((document["version"], document["publicationDate"],
                                  document["pageCount"]), (version, date, count))
                self.assertEqual(document["model"], model[:-1])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["identityResearch"]["partVersionCode"], "A")
                self.assertTrue(record["identityResearch"]["catalogIdMatchesThisPublication"])
                self.assertEqual(chip["geometry"], dict(capacityBytes=capacity, pageBytes=256))
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(record["verifiedValues"]["readId.transaction"]["value"],
                                 dict(opcode="9F", addressBytes=0, dummyBytes=0,
                                      responseHex=identifier))
                self.assertEqual(record["verifiedValues"]["clockHz"]["value"], 468750)
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])

    def test_zetta_q40_q16_q32_two_status_registers_and_timing(self):
        for model, status_us, chip_us in (
                ("ZD25Q40A", 25000, 7000000),
                ("ZD25Q16A", 25000, 20000000),
                ("ZD25Q32A", 15000, 30000000)):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual((status["source"], status["model"], status["protocol"]),
                                 ("Datasheet", model, "datasheet-only"))
                self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
                self.assertEqual(status["registers"][0]["bits"],
                                 ["BUSY", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", "SRP0"])
                self.assertEqual(status["registers"][1]["bits"],
                                 ["SRP1", "QE", "", "", "", "", "CMP", ""])
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all((r["readOnlyMask"], r["editableMask"]) == ("FF", "00")
                                    for r in status["registers"]))
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
                facts = record["protocolFacts"]
                self.assertEqual(facts["statusWrite"]["acceptedDataBytes"], [1, 2])
                self.assertEqual(facts["statusWrite"]["maxTimeUs"], status_us)
                self.assertEqual(facts["pageProgram"]["maxTimeUs"], 4000)
                self.assertEqual(facts["erase"]["maxTimeUsByBytes"],
                                 {"4096": 2000000, "65536": 3000000})
                self.assertEqual(facts["erase"]["chipEraseMaxTimeUs"], chip_us)
                self.assertNotIn("32768", facts["erase"]["maxTimeUsByBytes"])
                self.assertTrue(any("32 KiB" in field for field in record["remainingFields"]))
                self.assertEqual(chip["voltageMv"]["selected"], 0)
                for image in facts["statusAccess"]["visualReviewImages"]:
                    self.assertTrue((ROOT / image).is_file())
                    self.assertLess((ROOT / image).stat().st_size, 1024 * 1024)
        self.assertEqual(self.reviews["ZD25Q32A"]["protocolFacts"]["uniqueId"]["availability"],
                         "special order only")

    def test_zetta_lq64_status_security_and_erase_limits(self):
        chip, record = self.chips["ZD25LQ64A"], self.reviews["ZD25LQ64A"]
        status = chip["statusRegisters"]
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35", "2B"])
        self.assertEqual(status["registers"][0]["bits"],
                         ["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "SEC", "SRP0"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "", "", "", "", "CMP", "SUS"])
        self.assertEqual(status["registers"][2]["bits"],
                         ["Secured OTP", "LDSO", "", "", "", "", "", ""])
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(chip["voltageMv"]["selected"], 1800)
        self.assertEqual(record["verifiedValues"]["voltageOperatingRangeMv"]["value"],
                         dict(min=1650, max=1950))
        self.assertTrue(record["verifiedValues"]["voltageMv.selected"]["valid"])
        facts = record["protocolFacts"]
        self.assertEqual(facts["fastRead"]["maxClockHz"], 133000000)
        self.assertEqual(facts["statusWrite"]["sr2Only"],
                         dict(opcode="31", acceptedDataBytes=[1]))
        self.assertEqual(facts["erase"]["maxTimeUsByBytes"],
                         {"4096": 400000, "32768": 1500000, "65536": 3000000})
        self.assertEqual(facts["erase"]["chipEraseMaxTimeUs"], 150000000)
        otp = facts["securedOtp"]
        self.assertEqual((otp["bytes"], otp["enterOpcode"], otp["exitOpcode"]), (512, "B1", "C1"))
        self.assertEqual((otp["lockOpcode"], otp["lockDataBytes"]), ("2F", 0))
        self.assertFalse(otp["lockRequiresWriteEnable"])
        self.assertTrue(otp["customerLockOneTime"])
        self.assertLess((ROOT / otp["lockVisualReviewImage"]).stat().st_size, 1024 * 1024)
        self.assertTrue(any("tSUS" in field for field in record["remainingFields"]))

    def test_zetta_q20_q80_explicit_ordering_identity_scope(self):
        for model, capacity, density in (("ZD25Q20A", 262144, "20"),
                                         ("ZD25Q80A", 1048576, "80")):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(record["documents"][0]["model"], "ZD25Q40")
                self.assertEqual(record["verifiedValues"]["geometry.capacityBytes"]["value"], capacity)
                self.assertEqual(record["identityResearch"]["orderingDensityCode"], density)
                self.assertEqual(record["identityResearch"]["orderingPartVersionCode"], "A")
                self.assertFalse(record["identityResearch"]["standaloneDatasheetObtained"])
                self.assertFalse(record["identityResearch"]["otherDensityDeviceSpecificFieldsApplied"])
                self.assertNotIn("geometry.pageBytes", record["verifiedValues"])
                self.assertNotIn("voltageOperatingRangeMv", record["verifiedValues"])
                self.assertNotIn("statusRegisters.layout", record["reviewedFields"])
                self.assertNotIn("idMatch", record["reviewedFields"])
                self.assertEqual(chip["statusRegisters"]["source"], "NeoProgrammer 2.2.0.10")
                self.assertEqual(len(chip["statusRegisters"]["registers"]), 1)
                self.assertTrue(any("404" in attempt["result"] for attempt in record["sourceAttempts"]))

    def test_macronix_12865f_exact_publication_and_register_layouts(self):
        chip, record = self.chips["MX25L12865F"], self.reviews["MX25L12865F"]
        document, = record["documents"]
        self.assertEqual((document["publicationNumber"], document["version"],
                          document["publicationDate"], document["pageCount"]),
                         ("PM2216", "1.0", "2015-03-30", 100))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(chip["geometry"], dict(capacityBytes=16777216, pageBytes=256))
        self.assertEqual(chip["idMatch"], [dict(value="C22018", mask="FFFFFF")])
        status = chip["statusRegisters"]
        self.assertEqual((status["source"], status["model"], status["protocol"]),
                         ("Datasheet", "MX25L12865F", "datasheet-only"))
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "15", "2B"])
        self.assertEqual(status["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "QE", "SRWD"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["ODS0", "ODS1", "ODS2", "TB", "", "", "DC0", "DC1"])
        self.assertEqual(status["registers"][2]["bits"],
                         ["Secured OTP", "LDSO", "PSB", "ESB", "", "P_FAIL", "E_FAIL", "WPSEL"])
        self.assertEqual(status["writeCommands"], [])
        self.assertTrue(all((r["readOnlyMask"], r["editableMask"]) == ("FF", "00")
                            for r in status["registers"]))
        self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
        access = record["protocolFacts"]["statusAccess"]
        self.assertEqual((access["crVolatileMask"], access["crOtpMask"],
                          access["crReservedMask"]), ("C7", "08", "30"))
        self.assertEqual((access["odsFactoryDefault"], access["odsFactoryDefaultOhms"]), ("111", 30))
        self.assertEqual(access["qeFactoryDefault"], 0)
        self.assertTrue(record["protocolFacts"]["statusWrite"]["singleByteAcceptanceResolved"])
        self.assertEqual(record["protocolFacts"]["statusWrite"]["acceptedDataBytes"], [1, 2])

    def test_macronix_12865f_operation_timing_and_ordering_grade(self):
        record = self.reviews["MX25L12865F"]
        times = record["verifiedValues"]["maxTimeUs"]["value"]
        self.assertEqual(times, dict(statusWrite=40000, byteProgram=30, pageProgram=1500,
                                    sector4KiBErase=120000, block32KiBErase=650000,
                                    block64KiBErase=650000, chipErase=80000000))
        facts = record["protocolFacts"]
        self.assertEqual(facts["erase"]["opcodesByBytes"],
                         {"4096": "20", "32768": "52", "65536": "D8"})
        self.assertEqual(facts["fastRead"]["dummyCyclesByDc"],
                         {"00": 8, "01": 6, "10": 8, "11": 10})
        self.assertEqual((facts["fastRead"]["defaultMaxClockHz"],
                          facts["fastRead"]["maximumClockHz"]), (104000000, 133000000))
        self.assertEqual(record["verifiedValues"]["maxClockByInstructionHz"]["value"]
                         ["documentedOrderingGrade"], 104000000)
        self.assertEqual(facts["securedOtp"]["bytes"], 512)
        self.assertEqual(facts["securedOtp"]["lockDataBytes"], 0)
        self.assertTrue(facts["securedOtp"]["lockRequiresWriteEnable"])
        self.assertEqual(facts["suspend"]["opcode"], "B0")
        self.assertEqual(facts["suspend"]["resumeOpcode"], "30")
        self.assertEqual(facts["reset"]["recoveryMaxUsByOperation"]["chipErase"], 100000)
        self.assertEqual(self.chips["MX25L12865F"]["voltageMv"]["selected"], 0)
        self.assertTrue(any("104 MHz" in field for field in record["remainingFields"]))
        for page in (33, 95):
            image = ROOT / f"datasheets/macronix/MX25L12865F-page{page}.jpg"
            self.assertTrue(image.is_file())
            self.assertLess(image.stat().st_size, 1024 * 1024)

    def test_macronix_1005a_application_note_keeps_unspecified_fields_unverified(self):
        chip, record = self.chips["MX25L1005A"], self.reviews["MX25L1005A"]
        document, = record["documents"]
        self.assertEqual((document["publicationNumber"], document["version"],
                          document["publicationDate"], document["pageCount"]),
                         ("AN-109", "1.0", "2011-05-19", 9))
        self.assertEqual(document["pdfToPrintedPages"]["5"], 3)
        self.assertEqual(document["pdfToPrintedPages"]["8"], 6)
        self.assertEqual(record["status"], "fields-reviewed")
        values = record["verifiedValues"]
        self.assertEqual(values["geometry.capacityBytes"]["value"], 131072)
        self.assertEqual(values["idMatch.value"]["value"], "C22011")
        self.assertEqual(values["voltageOperatingRangeMv"]["value"], dict(min=2700, max=3600))
        self.assertEqual(values["maxClockByInstructionHz"]["value"]["read03"],
                         dict(min=1000, max=33000000))
        self.assertEqual(values["specifiedOperationMaximumTimes"]["value"],
                         dict(pageProgramUs=5000, blockEraseUs=2000000, chipEraseUs=2000000))
        self.assertEqual(values["documentedCommands"]["value"]["BE"], ["52", "D8"])
        self.assertNotIn("geometry.pageBytes", values)
        self.assertNotIn("statusRegisters.layout", values)
        self.assertNotIn("readId.transaction", values)
        self.assertFalse(record["identityResearch"]["standaloneDatasheetObtained"])
        self.assertEqual(chip["statusRegisters"]["source"], "NeoProgrammer 2.2.0.10")
        self.assertTrue(any("sector-erase" in field for field in record["remainingFields"]))

    def test_etron_c044_identity_geometry_and_addressed_identification(self):
        chip, record = self.chips["EM73C044VCF"], self.reviews["EM73C044VCF"]
        document, = record["documents"]
        self.assertEqual((document["model"], document["version"],
                          document["publicationDate"], document["pageCount"]),
                         ("EM73C044VCF-H", "1.03", "2024-08-22", 45))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(chip["geometry"], dict(capacityBytes=134217728, pageBytes=2048))
        self.assertEqual(chip["idMatch"], [dict(value="D525", mask="FFFF")])
        values = record["verifiedValues"]
        self.assertEqual(values["model.identity"]["value"]["environmentalSuffix"], "H")
        self.assertEqual(values["geometry.pagesPerBlock"]["value"], 64)
        self.assertEqual(values["geometry.blockCount"]["value"], 1024)
        self.assertEqual(values["voltageOperatingRangeMv"]["value"], dict(min=3000, max=3600))
        transaction = values["readId.transaction"]["value"]
        self.assertEqual((transaction["opcode"], transaction["addressBytes"],
                          transaction["startAddressHex"], transaction["dummyBytes"]),
                         ("9F", 1, "00", 0))
        self.assertTrue(transaction["repeatsManufacturerAndDevice"])
        self.assertEqual(record["selectionSettings"], dict(clockHz=0, supplyMv=0,
                         idMatch=[dict(value="D525", mask="FFFF")]))

    def test_etron_c044_read_only_registers_ecc_and_bad_block_sources(self):
        chip, record = self.chips["EM73C044VCF"], self.reviews["EM73C044VCF"]
        status = chip["statusRegisters"]
        self.assertEqual(status["source"], "Datasheet")
        self.assertEqual(status["regtype"], 10)
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["0FA0", "0FB0", "0FC0"])
        self.assertEqual(status["registers"][2]["bits"],
                         ["OIP", "WEL", "E_FAIL", "P_FAIL", "ECCS0", "ECCS1", "", ""])
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
        facts = record["protocolFacts"]
        self.assertEqual(facts["featureDefaultsHex"], {"A0": "38", "B0": "10", "C0": "00"})
        ecc = facts["ecc"]
        self.assertEqual((ecc["strengthBits"], ecc["stepDataBytes"], ecc["statusMask"]), (4, 512, "30"))
        self.assertEqual(ecc["correctedValues"], ["10", "30"])
        self.assertEqual(ecc["uncorrectableValues"], ["20"])
        self.assertEqual(facts["spareArea"]["eccParity"], dict(offset=32, length=32,
                         readValueWithEccEnabled="FF", writableWithEccEnabled=False))
        self.assertEqual(facts["badBlocks"]["minimumValidBlocks"], 1004)
        self.assertEqual(facts["badBlocks"]["scanPageWithinBlock"], 0)
        self.assertFalse(facts["badBlocks"]["markerWidthResolved"])

    def test_etron_c044_time_limits_and_unresolved_otp_protection(self):
        record = self.reviews["EM73C044VCF"]
        facts = record["protocolFacts"]
        self.assertEqual(record["verifiedValues"]["specifiedOperationMaximumTimes"]["value"],
                         dict(pageProgramUs=600, pageReadUs=160, powerOnUs=4000))
        self.assertEqual(facts["cacheRead"]["dummyBytes"], 1)
        self.assertEqual(facts["pageRead"]["rowAddressBytes"], 3)
        self.assertEqual(facts["blockErase"]["bytes"], 131072)
        self.assertEqual(facts["blockErase"]["typicalTimeUs"], 2000)
        self.assertFalse(facts["blockErase"]["maximumTimeSpecified"])
        self.assertNotIn("maxTimeUs", facts["blockErase"])
        self.assertFalse(facts["reset"]["maximumTimeSpecified"])
        self.assertFalse(facts["otp"]["readAfterLockResolved"])
        self.assertFalse(facts["otp"]["writePermissionResolved"])
        self.assertFalse(facts["protection"]["partialProtectionTableResolved"])
        self.assertTrue(any("extended ECC" in f for f in record["remainingFields"]))
        self.assertTrue(any("OTP_PRT" in f for f in record["remainingFields"]))
        for relative in facts["visualReviewImages"]:
            image = ROOT / relative
            self.assertTrue(image.is_file())
            self.assertLess(image.stat().st_size, 1024 * 1024)

    def test_avr_645_649_exact_device_definition_brown_out_metadata(self):
        for model in ("ATmega645P", "ATmega6450P", "ATmega649P", "ATmega6490P"):
            with self.subTest(model=model):
                record = self.reviews[model]
                definition = record["deviceDefinition"]
                root = ET.parse(ROOT / definition["savedFile"]).getroot()
                group = next(g for g in root.iter("register-group")
                             if g.get("name") == "FUSE" and g.find("register") is not None)
                extended = next(r for r in group if r.get("name") == "EXTENDED")
                bod = next(f for f in extended if f.get("name") == "BODLEVEL")
                self.assertEqual(bod.get("mask"), "0x06")
                self.assertEqual(definition["extendedFuse"]["bodLevelMaskHex"], "06")
                values = next(g for g in root.iter("value-group") if g.get("name") == "ENUM_BODLEVEL")
                self.assertEqual({v.get("name"): v.get("value") for v in values},
                                 {"DISABLED": "0x03", "1V8": "0x02", "2V7": "0x01", "4V3": "0x00"})
                self.assertFalse(definition["extendedFuse"]["appliedToCatalog"])

    def test_avr_645_649_extended_fuse_writes_disabled_for_source_disagreement(self):
        for model in ("ATmega645P", "ATmega6450P", "ATmega649P", "ATmega6490P"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                register = next(r for r in chip["features"]["avr"]["registers"] if r["name"] == "ext")
                self.assertEqual(register["bits"], ["RSTDISBL", "BODLEVEL0", "BODLEVEL1", "", "", "", "", ""])
                self.assertFalse(register["writable"])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertNotIn("features.avr.registers.ext.bits", record["reviewedFields"])
                facts = record["protocolFacts"]["brownOutSources"]
                self.assertEqual(facts["devicePackMaskHex"], "06")
                self.assertEqual(facts["datasheetEncodings"]["110"]["typicalMv"], 1800)
                self.assertFalse(facts["sourceAgreementResolved"])
                self.assertFalse(facts["extendedFuseWritesEnabled"])
                self.assertNotIn("ext", record["protocolFacts"]["isp"]["writeRegister"])
                self.assertEqual(facts["documentedWriteExtendedFuseCommand"], "ACA4")
                self.assertTrue(any("two-bit" in f for f in record["remainingFields"]))
                for relative in facts["visualReviewImages"]:
                    image = ROOT / relative
                    self.assertTrue(image.is_file())
                    self.assertLess(image.stat().st_size, 1024 * 1024)

    def test_xtx_08b_full_s_version_datasheet_does_not_establish_unsuffixed_model(self):
        record = self.reviews["XT25F08B"]
        document = next(d for d in record["documents"] if d.get("version") == "0.2")
        self.assertEqual((document["model"], document["publicationDate"], document["pageCount"]),
                         ("XT25F08B-S", "2020-04-01", 51))
        identity = record["candidateModelFacts"]["XT25F08B-S"]["fullDatasheetIdentity"]
        self.assertEqual(identity["internalVersion"], "S")
        self.assertEqual(identity["pages"], [47])
        self.assertFalse(identity["appliedToCatalog"])
        self.assertEqual(record["status"], "pending")
        self.assertFalse(record.get("verifiedValues"))

    def test_avr_exact_family_errata_preserve_brown_out_review_status(self):
        for model, number, count, date in (
                ("ATmega645P", "DS80001072A", 29, "2023-02"),
                ("ATmega6450P", "DS80001072A", 29, "2023-02"),
                ("ATmega649P", "DS80001006A", 26, "2022-03"),
                ("ATmega6490P", "DS80001006A", 26, "2022-03")):
            with self.subTest(model=model):
                record = self.reviews[model]
                document = next(d for d in record["documents"] if d.get("publicationNumber") == number)
                self.assertEqual((document["version"], document["pageCount"],
                                  document["publicationDate"]), ("A", count, date))
                self.assertTrue(document["url"].startswith("https://ww1.microchip.com/"))
                clarification = record["protocolFacts"]["brownOutSources"]["manufacturerClarificationReview"]
                self.assertEqual(clarification["publicationNumber"], number)
                self.assertFalse(clarification["bodFuseCodingClarificationPresent"])
                self.assertEqual(record["status"], "fields-reviewed")

    def test_avr_645_errata_bootloader_word_addresses_and_physical_pages(self):
        for model in ("ATmega645P", "ATmega6450P"):
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]["bootloader"]
                self.assertEqual(facts["addressUnitBytes"], 2)
                self.assertEqual(facts["bootSizeWordsByBootsz"], {"11": 512, "10": 1024, "01": 2048, "00": 4096})
                self.assertEqual(facts["bootResetWordAddressByBootsz"],
                                 {"11": "7E00", "10": "7C00", "01": "7800", "00": "7000"})
                self.assertEqual(facts["rww"]["pageCount"], 224)
                self.assertEqual(facts["nrww"]["pageCount"], 32)
                self.assertEqual(record["verifiedValues"]["physicalFlashPageBytes.errata"]["value"], 256)
                image, = facts["visualReviewImages"]
                self.assertTrue((ROOT / image).is_file())
                self.assertLess((ROOT / image).stat().st_size, 1024 * 1024)

    def test_avr_hvb_regulator_topology_and_external_supply_requirements(self):
        for model in ("ATmega16HVB", "ATmega32HVB"):
            with self.subTest(model=model):
                record = self.reviews[model]
                topology = record["verifiedValues"]["digitalSupplyTopology"]["value"]
                self.assertEqual(topology["supplyInputPin"], "VFET")
                self.assertEqual(topology["regulatorOutputPin"], "VREG")
                self.assertEqual(topology["digitalSupplyNormallyConnectedTo"], "VREG")
                self.assertEqual(topology["regulatorOutputNominalMv"], 3300)
                self.assertEqual(topology["regulatorDecouplingMinimumUf"], 1)
                facts = record["protocolFacts"]["powerSupply"]
                self.assertEqual(facts["vfetOperatingRangeMv"], dict(min=4000, max=18000))
                self.assertEqual(facts["programmingDiagramVfetRangeMv"], dict(min=4000, max=25000))
                self.assertFalse(facts["digitalExternalProgrammingSupplyRangeSpecified"])
                self.assertFalse(facts["programmingDiagramUpperVoltageApplicabilityResolved"])
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertEqual(self.chips[model]["voltageMv"]["selected"], 0)

    def test_macronix_3273f_ods_default_remains_unresolved(self):
        record = self.reviews["MX25L3273F"]
        access = record["protocolFacts"]["statusAccess"]
        self.assertEqual((access["crVolatileMask"], access["crReservedMask"]), ("41", "B6"))
        self.assertFalse(access["odsDefaultResolved"])
        self.assertEqual(access["odsDefaultByParagraph"], 1)
        self.assertEqual(access["odsDefaultByTable"], 0)
        self.assertNotIn("odsDefault", access)
        self.assertIn("ODS factory default value", record["remainingFields"])
        item = next(i for i in record["unresolvedItems"] if i["field"] == "ODS factory default value")
        self.assertEqual(item["pages"], [22])
        image = ROOT / access["visualReviewImages"][0]
        self.assertTrue(image.is_file())
        self.assertLess(image.stat().st_size, 1024 * 1024)

    def test_sanyo_fw406_revision_23_addresses_and_program_timing(self):
        record = self.reviews["LE25FW406M"]
        document = next(d for d in record["documents"] if d.get("publicationDate") == "2004-09-28")
        self.assertEqual((document["pageCount"], document["printedPageCount"]), (21, 18))
        facts = record["modelVariantFacts"]["2.3"]["facts"]
        self.assertEqual(facts["packageModels"],
                         {"LE25FW406M": "SOP8", "LE25FW406T": "MSOP8", "LE25FW406H": "VSON8"})
        self.assertEqual(facts["sectorAddressSignificantBits"], "A18:A16")
        self.assertEqual(facts["programTimingBreakpointBytes"], 32)
        self.assertEqual(facts["typProgramUsPerByte1To32ByAcTable"], 40)
        self.assertEqual(facts["typProgramUsPerByte1To32ByDescription"], 30)
        self.assertFalse(facts["programTypicalTimeResolved"])
        self.assertFalse(facts["statusWriteFlowchartReadyConditionResolved"])
        self.assertFalse(facts["pageProgramFlowchartReadyConditionResolved"])
        self.assertEqual((facts["maxProgramUsPerByte1To32"], facts["maxProgramMs33To256"]), (50, 2.5))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertEqual(self.chips["LE25FW406M"]["idMatch"], [])
        self.assertEqual(self.chips["LE25FW406M"]["statusRegisters"]["writeCommands"], [])

    def test_sanyo_u20amb_official_candidate_preserves_unsuffixed_identity(self):
        record = self.reviews["LE25U20A"]
        candidate = record["candidateModelFacts"]["LE25U20AMB"]
        document = candidate["document"]
        self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                         ("February 2017 - Rev. 1", "2017-02", 22))
        self.assertEqual(document["sourceType"], "manufacturer")
        self.assertTrue(document["url"].startswith("https://www.onsemi.com/"))
        self.assertEqual(candidate["facts"]["orderingCode"], "LE25U20AMB-AH")
        self.assertEqual(candidate["facts"]["jedecId9F"], "62061200")
        facts = candidate["protocolFacts"]
        self.assertEqual(facts["statusNonvolatileMaskHex"], "8C")
        self.assertEqual(facts["maxTimeMs"], dict(pageProgram=5, smallSectorErase=150,
                         sectorErase=250, chipErase=1600, writeStatus=15))
        self.assertEqual(facts["typPageProgramMsBySummaryAndAcTable"], 4)
        self.assertEqual(facts["typPageProgramMsByDescription"], 2)
        self.assertFalse(facts["typicalProgramTimeResolved"])
        self.assertFalse(facts["exactCatalogModelRelationEstablished"])
        self.assertFalse(facts["appliedToCatalog"])
        self.assertEqual(record["status"], "pending")
        self.assertFalse(record.get("verifiedValues"))
        self.assertEqual(self.chips["LE25U20A"]["statusRegisters"]["source"], "NeoProgrammer 2.2.0.10")

    def test_sanyo_exact_a_variants_keep_non_pdf_attempts_unverified(self):
        for model in ("LE25FW406AM", "LE25FU206A", "LE25FW406A"):
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["status"], "pending")
                self.assertFalse(record.get("verifiedValues"))
                self.assertFalse(record["documents"])
                self.assertTrue(record["sourceAttempts"])
                self.assertTrue(any(a.get("httpStatus") == 200 and
                                ("not a PDF" in a.get("result", "") or
                                 "No manufacturer PDF" in a.get("result", ""))
                                for a in record["sourceAttempts"]))


    def test_ace_a_series_candidates_preserve_unsuffixed_models(self):
        for base, capacity in (("ACE93C56", 256), ("ACE93C66", 512)):
            for bits in (8, 16):
                with self.subTest(model=base, bits=bits):
                    model = f"{base}@{bits}"
                    chip, record = self.chips[model], self.reviews[model]
                    document, = [d for d in record["documents"] if d["version"] == "1.3"]
                    self.assertEqual((document["version"], document["pageCount"]), ("1.3", 16))
                    candidate = record["candidateModelFacts"][base + "A"]
                    facts = candidate["facts"]
                    self.assertEqual((facts["capacityBytes"], facts["wordBits"]), (capacity, bits))
                    self.assertEqual(facts["wordWriteBytes"], bits // 8)
                    self.assertEqual(facts["organizationPin"], "GND" if bits == 8 else "VCC")
                    self.assertFalse(facts["exactCatalogModelRelationEstablished"])
                    self.assertFalse(facts["appliedToCatalog"])
                    self.assertEqual(record["status"], "reviewed" if bits == 16 else "fields-reviewed")
                    self.assertEqual(record["documents"][0]["version"], "VER 1.5")
                    self.assertFalse(record["verifiedScope"]["candidateASuffixEquivalenceAsserted"])
                    self.assertEqual(chip["geometry"]["pageBytes"], bits // 8)

    def test_ace_a_series_instruction_and_time_disagreements(self):
        for base in ("ACE93C56", "ACE93C66"):
            for bits in (8, 16):
                with self.subTest(model=base, bits=bits):
                    facts = self.reviews[f"{base}@{bits}"]["candidateModelFacts"][base + "A"]["facts"]
                    self.assertEqual((facts["writeOpcodeBitsByTable"], facts["writeOpcodeBitsByDiagram"]),
                                     ("00", "01"))
                    self.assertEqual((facts["eraseOpcodeBitsByTable"], facts["eraseOpcodeBitsByDiagram"]),
                                     ("01", "11"))
                    self.assertEqual((facts["ewdsOpcodeBitsByTable"], facts["ewdsOpcodeBitsByDiagram"]),
                                     ("11", "00"))
                    self.assertFalse(facts["writeAndEraseOpcodeAgreementResolved"])
                    self.assertEqual(facts["writeCycleMaximumMsByFeatureList"], 5)
                    self.assertEqual(facts["writeCycleMaximumMsByAcTableAt4500To5500Mv"], 10)
                    self.assertFalse(facts["writeCycleMaximumResolved"])
                    for image in facts["visualReviewImages"]:
                        self.assertTrue((ROOT / image).is_file())
                        self.assertLess((ROOT / image).stat().st_size, 1024 * 1024)

    def test_giantec_f512_source_attempts_do_not_establish_fields(self):
        record = self.reviews["GT25F512"]
        self.assertEqual(record["status"], "pending")
        self.assertFalse(record.get("verifiedValues"))
        self.assertFalse(record["documents"])
        self.assertTrue(any("eeworld" in a["url"] for a in record["sourceAttempts"]))
        self.assertTrue(any(a["url"].endswith("/norxp/556") and a.get("httpStatus") == 200
                            for a in record["sourceAttempts"]))
        self.assertEqual(self.chips["GT25F512"]["statusRegisters"]["source"], "NeoProgrammer 2.2.0.10")


    def test_spansion_cypress_h_erase_time_boundary_remains_unspecified(self):
        for model, number, date, count, chip_ms in (
                ("S25FL204K", "002-00722", "2017-11-09", 35, (7000, 8400)),
                ("S25FL208K", "002-00721", "2017-05-30", 33, (15000, 18000))):
            with self.subTest(model=model):
                record = self.reviews[model]
                document = next(d for d in record["documents"] if d.get("version") == "*H")
                self.assertEqual((document["publicationNumber"], document["publicationDate"],
                                  document["pageCount"]), (number, date, count))
                self.assertEqual(document["sourceType"], "manufacturer")
                self.assertTrue(document["url"].startswith("https://www.infineon.cn/"))
                facts = record["protocolFacts"]["manufacturerRevisionReview"]
                self.assertEqual(facts["identification9FHex"], "014013" if model.endswith("204K") else "014014")
                timing = record["verifiedValues"]["manufacturerRevisionTiming"]["value"]
                self.assertEqual(timing["blockEraseMaximumMsByCycleCondition"],
                                 {"lessThan10000": 2000, "greaterThan10000": 5300})
                self.assertEqual(timing["chipEraseMaximumMsByCycleCondition"],
                                 dict(zip(("lessThan10000", "greaterThan10000"), chip_ms)))
                self.assertFalse(timing["exact10000CycleMaximumSpecified"])
                self.assertFalse(facts["remainingEnduranceBoundaryResolved"])
                self.assertEqual(record["status"], "fields-reviewed")

    def test_spansion_208k_cypress_h_organization_text_disagreements(self):
        record = self.reviews["S25FL208K"]
        facts = record["protocolFacts"]["manufacturerRevisionReview"]
        self.assertEqual(facts["pageCountByCover"], 4096)
        self.assertEqual(facts["pageCountByOrganizationText"], 4098)
        self.assertFalse(facts["pageCountTextAgreementResolved"])
        self.assertEqual(facts["physicalBlockCount"], 16)
        self.assertEqual(facts["wholeArrayBlockCountByProtectionTable"], 32)
        self.assertFalse(facts["wholeArrayProtectionBlockCountAgreementResolved"])
        self.assertTrue(facts["catalogGeometryConfirmedIndependently"])
        self.assertTrue(facts["catalogWholeArrayProtectionConfirmedIndependently"])
        self.assertEqual(record["remainingFields"], ["Erase-time endurance boundary"])
        self.assertEqual(self.chips["S25FL208K"]["geometry"],
                         dict(capacityBytes=1048576, pageBytes=256))

    def test_ucun_hq40_exact_manufacturer_identification_and_scope(self):
        chip, record = self.chips["UC25HQ40"], self.reviews["UC25HQ40"]
        document, = record["documents"]
        self.assertEqual((document["model"], document["version"],
                          document["publicationDate"], document["pageCount"]),
                         ("UC25HQ40", "2.0", "2020-12-18", 66))
        self.assertEqual(document["sourceType"], "manufacturer")
        self.assertTrue(document["url"].startswith("https://www.ucuntech.com/"))
        self.assertEqual(chip["geometry"], dict(capacityBytes=524288, pageBytes=256))
        self.assertEqual(chip["idMatch"], [dict(value="B36013", mask="FFFFFF")])
        self.assertEqual(chip["voltageMv"]["selected"], 3300)
        self.assertEqual(record["verifiedValues"]["readId.transaction"]["value"],
                         dict(opcode="9F", addressBytes=0, dummyBytes=0,
                              responseBytes=3, responseHex="B36013"))
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
        self.assertNotIn("profile", chip)

    def test_ucun_hq40_status_layout_and_device_permissions(self):
        chip, record = self.chips["UC25HQ40"], self.reviews["UC25HQ40"]
        status = chip["statusRegisters"]
        self.assertEqual((status["source"], status["model"], status["protocol"]),
                         ("Datasheet", "UC25HQ40", "datasheet-only"))
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
        self.assertEqual(status["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", "SRP0"])
        self.assertEqual(status["registers"][1]["bits"],
                         ["SRP1", "QE", "SUS2", "LB1 (OTP)", "LB2 (OTP)",
                          "LB3 (OTP)", "CMP", "SUS1"])
        self.assertEqual(status["writeCommands"], [])
        self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"]) ==
                            ("FF", "00", "00") for r in status["registers"]))
        self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
        access = record["verifiedValues"]["statusRegisters.deviceAccess"]["value"]
        self.assertEqual((access["sr1ReadOnlyMask"], access["sr1NonvolatileWritableMask"],
                          access["sr2ReadOnlyMask"], access["sr2NonvolatileWritableMask"],
                          access["sr2OtpMask"]), ("03", "FC", "84", "43", "38"))
        write = record["protocolFacts"]["statusWrite"]
        self.assertEqual((write["dataBytes"], write["dataOrder"], write["maxTimeUs"]),
                         (2, ["S7:S0", "S15:S8"], 12000))

    def test_ucun_hq40_protection_timing_and_remaining_source_questions(self):
        record = self.reviews["UC25HQ40"]
        facts = record["protocolFacts"]
        self.assertEqual(facts["clockLimits"]["read03MaxHz"], 40000000)
        self.assertEqual(facts["clockLimits"]["quadMaximaPrintedValue"], "X")
        self.assertEqual(facts["pageProgram"]["maxTimeUs"], 2500)
        self.assertEqual([(t["opcode"], t["sizeBytes"], t["maxTimeUs"])
                          for t in facts["erase"]["types"]],
                         [("81", 256, 12000), ("20", 4096, 12000),
                          ("52", 32768, 12000), ("D8", 65536, 12000)])
        ranges = facts["protection"]["cmp0RangesByCode"]
        self.assertEqual([r["code"] for r in ranges], list(range(32)))
        self.assertEqual(ranges[0], dict(code=0, start=None, end=None))
        self.assertEqual(ranges[17], dict(code=17, start=0x7F000, end=0x7FFFF))
        self.assertEqual(ranges[25], dict(code=25, start=0, end=0xFFF))
        self.assertFalse(facts["protection"]["chipEraseConditionAgreementResolved"])
        self.assertFalse(facts["security"]["suspendReadLatencyAgreementResolved"])
        self.assertTrue(facts["deepPowerDown"]["releaseOpcodeConfirmedIndependently"])
        self.assertEqual(facts["deepPowerDown"]["releaseOpcode"], "AB")
        self.assertEqual((facts["suspendResume"]["programSuspendMask"],
                          facts["suspendResume"]["eraseSuspendMask"]), ("04", "80"))
        self.assertEqual(len(record["remainingFields"]), 3)

    def test_ucun_other_models_require_their_own_publications(self):
        for model in ("UC25HQ80", "UC25HQ16", "UC25HQ32",
                      "UC25WQ40", "UC25WQ80", "UC25WQ16", "UC25WQ32"):
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["status"], "pending")
                self.assertEqual(record["documents"], [])
                self.assertFalse(record.get("verifiedValues"))
                self.assertEqual(self.chips[model]["statusRegisters"]["source"],
                                 "NeoProgrammer 2.2.0.10")
                self.assertTrue(record["sourceAttempts"])

    def test_everspin_mr25h128_a_ordering_remains_candidate_only(self):
        record = self.reviews["MR25H128"]
        self.assertEqual(record["status"], "pending")
        self.assertFalse(record.get("verifiedValues"))
        candidate = record["candidateModelFacts"]["MR25H128A"]
        self.assertEqual(record["documents"][0]["publicationDate"], "2018-03-23")
        ordering = candidate["facts"]["ordering"]
        self.assertEqual(ordering["revisionCode"], "A")
        self.assertTrue(ordering["revisionCodeMandatoryInPrintedDecoder"])
        self.assertFalse(ordering["exactUnsuffixedCatalogRelationEstablished"])
        self.assertEqual(ordering["industrial"], ["MR25H128ACDF", "MR25H128ACDFR"])
        self.assertEqual(candidate["facts"]["powerOn"]["startupMinUs"], 400)
        self.assertTrue(any(a.get("url") == "https://www.everspin.com/unisyst"
                            for a in record["sourceAttempts"]))

    def test_cypress_016q_automotive_a_timing_has_explicit_grade_scope(self):
        chip, record = self.chips["CY15E016Q"], self.reviews["CY15E016Q"]
        document = next(d for d in record["documents"]
                        if d.get("publicationNumber") == "002-10236")
        self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                         ("*B", "2017-04-18", 20))
        grade = record["verifiedValues"]["automotiveAGrade"]["value"]
        self.assertEqual(grade["orderCodes"], ["CY15E016Q-SXA", "CY15E016Q-SXAT"])
        self.assertEqual(grade["operatingTemperatureC"], dict(min=-40, max=85))
        self.assertEqual((grade["clockMaxHz"], grade["clockHighMinNs"], grade["clockLowMinNs"]),
                         (20000000, 22, 22))
        self.assertEqual(grade["statusBitsLowFirst"],
                         ["0", "WEL", "BP0", "BP1", "0", "0", "0", "WPEN"])
        self.assertEqual(grade["retentionMinYearsByTemperatureC"], {"85": 10, "75": 38, "65": 151})
        self.assertFalse(grade["automotiveEClockColumnsClarified"])
        self.assertFalse(grade["catalogTemperatureGradeSelected"])
        self.assertEqual((chip["clockHz"], chip["voltageMv"]["selected"]), (0, 0))
        self.assertEqual(record["status"], "fields-reviewed")
        image_facts = self.reviews["CY15E064Q"]["protocolFacts"]["clockTableVisualReview"]
        self.assertFalse(image_facts["columnConditionsVisible"])
        for image in image_facts["visualReviewImages"]:
            self.assertTrue((ROOT / image).is_file())
            self.assertLess((ROOT / image).stat().st_size, 1024 * 1024)

    def test_fremont_exact_model_status_layout_and_otp_access(self):
        for model in ("FT25H02", "FT25H04", "FT25L02", "FT25L04", "FT25H16"):
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                status = chip["statusRegisters"]
                self.assertEqual((status["source"], status["model"], status["protocol"]),
                                 ("Datasheet", model, "datasheet-only"))
                self.assertEqual(status["writeCommands"], [])
                self.assertTrue(all((r["readOnlyMask"], r["editableMask"], r["oneTimeMask"]) ==
                                    ("FF", "00", "00") for r in status["registers"]))
                self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
                self.assertEqual(record["status"], "fields-reviewed")
                self.assertFalse(record["verification"]["programEraseExecutorConfigured"])
                self.assertNotIn("profile", chip)
                if model == "FT25H16":
                    self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
                    self.assertEqual(status["registers"][0]["bits"],
                                     ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "BP4", "SRP"])
                    self.assertEqual(status["registers"][1]["bits"],
                                     ["", "QE", "LB (OTP)", "", "", "", "CMP", "SUS"])
                    access = record["verifiedValues"]["statusRegisters.deviceAccess"]["value"]
                    self.assertEqual((access["sr1ReadOnlyMask"], access["sr1NonvolatileWritableMask"],
                                      access["sr2ReadOnlyOrReservedMask"],
                                      access["sr2NonvolatileWritableMask"], access["sr2OtpMask"]),
                                     ("03", "FC", "B9", "42", "04"))
                else:
                    self.assertEqual(status["registers"][0]["bits"],
                                     ["WIP", "WEL", "BP0", "BP1", "BP2", "", "", "SRWD (OTP)"])
                    access = record["verifiedValues"]["statusRegisters.deviceAccess"]["value"]
                    self.assertEqual((access["readOnlyOrReservedMask"],
                                      access["nonvolatileWritableMask"], access["otpMask"]),
                                     ("63", "1C", "80"))
                    self.assertTrue(access["srwdPermanentlyLocksStatusWrites"])
                    self.assertFalse(access["hardwareWpPin"])
                    self.assertFalse(access["hardwareHoldPin"])

    def test_fremont_exact_identifiers_supplies_and_program_erase_limits(self):
        cases = [("FT25H02", "0E4012", 3300, 2000, 300000, 5000000),
                 ("FT25H04", "0E4013", 3300, 2000, 300000, 10000000),
                 ("FT25L02", "0E6012", 1800, 2600, 360000, 5000000),
                 ("FT25L04", "0E6013", 1800, 2600, 360000, 10000000),
                 ("FT25H16", "0E4015", 3300, 2400, 300000, 25000000)]
        for model, identifier, supply, pp, se, ce in cases:
            with self.subTest(model=model):
                chip, record = self.chips[model], self.reviews[model]
                self.assertEqual(chip["idMatch"], [dict(value=identifier, mask="FFFFFF")])
                self.assertEqual(chip["voltageMv"]["selected"], supply)
                transaction = record["verifiedValues"]["readId.transaction"]["value"]
                self.assertEqual(transaction, dict(opcode="9F", addressBytes=0, dummyBytes=0,
                                                   responseBytes=3, responseHex=identifier))
                facts = record["protocolFacts"]
                self.assertEqual((facts["pageProgram"]["opcode"], facts["pageProgram"]["addressBytes"],
                                  facts["pageProgram"]["maxDataBytes"], facts["pageProgram"]["maxTimeUs"]),
                                 ("02", 3, 256, pp))
                self.assertEqual(facts["erase"]["types"][0],
                                 dict(opcode="20", sizeBytes=4096, maxTimeUs=se))
                self.assertEqual(facts["erase"]["chipEraseMaxTimeUs"], ce)
                self.assertEqual(facts["erase"]["chipEraseOpcodes"], ["60", "C7"])
                self.assertEqual(record["selectionSettings"], dict(clockHz=468750, supplyMv=supply,
                                                                  idMatch=chip["idMatch"]))

    def test_fremont_small_density_protection_and_source_version_scope(self):
        for model in ("FT25H02", "FT25H04", "FT25L02", "FT25L04"):
            with self.subTest(model=model):
                record = self.reviews[model]
                document, = record["documents"]
                self.assertEqual(document["pageCount"], 32)
                self.assertEqual(document["revisionHistory"]["date"], "2014-12-12")
                facts = record["protocolFacts"]
                self.assertFalse(facts["publication"]["version11HistoryEntryPresent"])
                self.assertEqual(facts["publication"]["printedVersions"],
                                 [dict(version="1.0", firstPdfPage=1, lastPdfPage=13),
                                  dict(version="1.1", firstPdfPage=14, lastPdfPage=32)])
                protection = facts["protection"]
                self.assertTrue(protection["srwdPermanent"])
                self.assertTrue(protection["statusWritesDisabledAfterSrwd"])
                self.assertTrue(protection["chipEraseRequiresAllBpZero"])
                self.assertEqual(len(protection["codeRanges"]), 4 if model.endswith("02") else 8)
                self.assertEqual(protection["bp2HighCodesSpecified"], not model.endswith("02"))
                current = facts["currentSpecification"]
                self.assertEqual((current["featureActiveMaximumMa"], current["dcFastReadMaximumMa"],
                                  current["dcReadMaximumMa"]), (10, 20, 18))
                self.assertFalse(current["agreementResolved"])
                self.assertTrue(any("Publication revision" in f for f in record["remainingFields"]))
                self.assertTrue(any("Maximum active current" in f for f in record["remainingFields"]))

    def test_fremont_low_voltage_timing_conditions_remain_unresolved(self):
        for model in ("FT25L02", "FT25L04"):
            with self.subTest(model=model):
                record = self.reviews[model]
                facts = record["protocolFacts"]
                difference = facts["electricalSourceDifferences"]
                self.assertEqual(difference["featureSupplyMv"], dict(min=1650, max=1950))
                self.assertEqual(difference["acHeadingSupplyMv"], dict(min=2700, max=3600))
                self.assertEqual((difference["featurePageProgramTypicalUs"],
                                  difference["acPageProgramTypicalUs"]), (2000, 1800))
                self.assertFalse(difference["acLimitsApplicableToSelectedSupplyEstablished"])
                self.assertFalse(facts["operatingClockLimits"]["lowVoltageConditionsEstablished"])
                self.assertFalse(facts["powerOn"]["writeInhibitRangeCompatibleWithOperatingSupply"])
                self.assertNotIn("clockHz", record["reviewedFields"])
                self.assertEqual(facts["pageProgram"]["maxTimeSupplyScope"],
                                 "2.7-3.6 V printed AC condition")

    def test_fremont_h16_conflicting_protection_and_security_commands(self):
        record = self.reviews["FT25H16"]
        self.assertEqual((record["documents"][0]["version"], record["documents"][0]["publicationDate"]),
                         ("Preliminary 1.1", "2014-10-29"))
        facts = record["protocolFacts"]
        self.assertEqual(facts["statusWrite"]["acceptedDataBytes"], [1, 2])
        self.assertEqual(facts["statusWrite"]["oneByteClearsFields"], ["CMP", "QE"])
        protection = facts["protectionTables"]
        self.assertEqual((protection["table10PrintedCmp"], protection["table11PrintedCmp"]), (1, 1))
        self.assertFalse(protection["cmp0TablePresent"])
        self.assertFalse(protection["agreementResolved"])
        self.assertFalse(protection["chipEraseConditionByStatusDescription"]
                         ["agreementWithProtectionTablesResolved"])
        self.assertEqual(facts["continuousReadReset"]["opcodeByCommandTable"], "FF")
        self.assertEqual(facts["continuousReadReset"]["opcodeByFigure28"], "06")
        security = facts["security"]
        self.assertEqual((security["eraseAddressBytesBySection26"],
                          security["eraseAddressBytesByFigure31"]), (0, 3))
        self.assertFalse(security["eraseAddressLengthAgreementResolved"])
        self.assertFalse(security["eraseGranularityAgreementResolved"])
        self.assertEqual(len(record["remainingFields"]), 4)

    def test_pmc_lq016_draft_corrects_layout_without_enabling_status_writes(self):
        chip, record = self.chips["Pm25LQ016"], self.reviews["Pm25LQ016"]
        document = record["documents"][0]
        self.assertEqual((document["version"], document["publicationDate"], document["pageCount"]),
                         ("DRAFT Rev. 0.5", "2012-06", 53))
        status = chip["statusRegisters"]
        self.assertEqual((status["source"], status["model"], status["protocol"]),
                         ("Datasheet", "Pm25LQ016", "datasheet-only"))
        self.assertEqual(status["registers"][0]["bits"],
                         ["WIP", "WEL", "BP0", "BP1", "BP2", "BP3", "QE", "SRWD"])
        self.assertEqual((status["registers"][0]["readOnlyMask"],
                          status["registers"][0]["editableMask"]), ("FF", "00"))
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
        self.assertEqual(chip["idMatch"], [dict(value="7F9D0045", mask="FFFFFFFF")])
        self.assertNotIn("idMatch.value", record["reviewedFields"])
        self.assertNotIn("profile", chip)

    def test_pmc_lq016_draft_timings_and_source_conflicts_remain_explicit(self):
        record = self.reviews["Pm25LQ016"]
        facts = record["protocolFacts"]
        self.assertEqual(facts["maxTimeUs"], dict(statusWrite=2000, pageProgram=700,
                         sectorErase=150000, blockErase=2000000, chipErase=10000000))
        self.assertEqual(facts["read"]["maxClockHz"], 33000000)
        self.assertEqual(facts["fastRead"]["maxClockHz"], 104000000)
        self.assertEqual(facts["powerOn"]["readAccessDelayMinUs"], 150)
        self.assertEqual(facts["powerOn"]["writeInhibitMv"], 2000)
        self.assertFalse(facts["statusWrite"]["qeWriteDescriptionAgreementResolved"])
        quad = facts["quadPageProgram"]
        self.assertEqual((quad["laneWidthsByProse"], quad["laneWidthsByWaveform"]),
                         ([4, 4, 4], [1, 1, 4]))
        self.assertFalse(quad["transactionAgreementResolved"])
        self.assertEqual((facts["security"]["commandTableBytes"],
                          facts["security"]["bodyDataBytes"]), (65, 256))
        self.assertFalse(facts["security"]["capacityAgreementResolved"])
        self.assertFalse(facts["deepPowerDown"]["availabilityAgreementResolved"])
        self.assertEqual(facts["safeGuard"]["programPrefixOpcodes"], ["55", "AA", "A0", "55"])
        self.assertEqual(facts["safeGuard"]["erasePrefixOpcodes"], ["55", "AA", "80", "AA"])
        self.assertEqual(facts["safeGuard"]["readOpcode"], "2F")
        self.assertEqual(len(record["remainingFields"]), 8)
        for image in facts["visualReviewImages"]:
            self.assertTrue((ROOT / image).is_file())
            self.assertLess((ROOT / image).stat().st_size, 1024 * 1024)

    def test_pmc_lq016_c_identification_does_not_transfer_unsuffixed_fields(self):
        chip, record = self.chips["Pm25LQ016C"], self.reviews["Pm25LQ016C"]
        self.assertEqual(record["status"], "fields-reviewed")
        self.assertNotIn("idMatch.value", record["verifiedValues"])
        self.assertEqual(record["verifiedValues"]["readId.byRevision"]["value"]["0.5"], "7F9D45")
        identification = record["protocolFacts"]["readId"]
        self.assertEqual((identification["responseBytes"], identification["responseHex"]),
                         (3, "7F9D45"))
        protection = record["protocolFacts"]["protection"]
        self.assertEqual([r["code"] for r in protection["codeRanges"]], list(range(16)))
        self.assertEqual(protection["codeRanges"][1], dict(code=1, start=0x1F0000, end=0x1FFFFF))
        self.assertEqual(protection["codeRanges"][10], dict(code=10, start=0, end=0xFFFFF))
        self.assertFalse(record["scope"]["unsuffixedBodyAppliesToCModelEstablished"])
        self.assertNotIn("geometry.pageBytes", record["reviewedFields"])
        self.assertEqual(chip["voltageMv"]["selected"], 0)
        self.assertEqual(chip["statusRegisters"]["source"], "NeoProgrammer 2.2.0.10")

    def test_pmc_lq016_revision_07_does_not_replace_05_id_or_timing(self):
        record = self.reviews["Pm25LQ016"]
        revision = record["additionalRevisionFacts"]["0.7"]
        self.assertEqual(revision["identification"]["explicitModel"], "Pm25LQ016C")
        self.assertEqual(revision["identification"]["response9FHex"], "9D1445")
        self.assertEqual(revision["maxTimeUs"], dict(statusWrite=10000, pageProgram=2000,
                         sectorErase=450000, blockErase=1500000, chipErase=10000000))
        self.assertEqual((revision["security"]["controlAddressHexByNote"],
                          revision["security"]["commandTableBytes"]), ("0000FF", 256))
        self.assertFalse(revision["security"]["controlLocationAgreementResolved"])
        self.assertEqual(revision["otpProgramTimingPrinted"], dict(typical=0.5, maximum=1, unit="ns"))
        self.assertFalse(revision["dateAgreementResolved"])
        self.assertFalse(revision["sectorUnlock"]["lowAddressBitsAgreementResolved"])
        self.assertEqual(record["protocolFacts"]["pageProgram"]["maxTimeUs"], 700)
        c_record = self.reviews["Pm25LQ016C"]
        self.assertEqual([r["responseHex"] for r in c_record["identificationRevisions"]],
                         ["7F9D45", "9D1445"])
        self.assertFalse(c_record["scope"]["catalogMatchIdentifiesPhysicalRevision"])
        self.assertTrue(any("9D1445" in f for f in c_record["remainingFields"]))

    def test_fidelix_q16b_exact_manual_corrects_registers_and_supply(self):
        chip, record = self.chips["FM25Q16B"], self.reviews["FM25Q16B"]
        self.assertEqual((record["status"], record["documents"][0]["pageCount"]),
                         ("fields-reviewed", 62))
        self.assertEqual(record["documents"][0]["publicationDate"], "2011-11-16")
        self.assertEqual(chip["voltageMv"]["selected"], 3300)
        self.assertEqual(chip["idMatch"], [dict(value="F83215", mask="FFFFFF")])
        status = chip["statusRegisters"]
        self.assertEqual((status["source"], status["model"], status["protocol"]),
                         ("Datasheet", "FM25Q16B", "datasheet-only"))
        self.assertEqual([r["readCommand"] for r in status["registers"]], ["05", "35"])
        self.assertEqual(status["registers"][0]["bits"],
                         ["BUSY", "WEL", "BP0", "BP1", "BP2", "TB", "SEC", "SRP0"])
        self.assertEqual(status["registers"][1]["bits"], ["SRP1", "QE", "", "", "", "", "", ""])
        self.assertTrue(all((r["readOnlyMask"], r["editableMask"]) == ("FF", "00")
                            for r in status["registers"]))
        self.assertEqual(status["writeCommands"], [])
        self.assertEqual(record["verifiedValues"]["statusRegisters.layout"], status)
        self.assertNotIn("profile", chip)

    def test_fidelix_q16b_status_timing_protection_and_security_transactions(self):
        facts = self.reviews["FM25Q16B"]["protocolFacts"]
        self.assertEqual((facts["read"]["maxClockHz"], facts["clockLimits"]["industrialFastMaxHz"]),
                         (50000000, 85000000))
        self.assertEqual(facts["clockLimits"]["commercialHighVoltageFastMaxHz"], 104000000)
        self.assertEqual(facts["maxTimeUs"], dict(statusWrite=15000, byteProgram=150, pageProgram=5000,
                         sectorErase=300000, blockErase32K=1000000, blockErase64K=1500000, chipErase=50000000))
        self.assertEqual(facts["statusWrite"]["acceptedDataBytes"], [1, 2])
        self.assertEqual(facts["statusWrite"]["oneByteClearsFields"], ["QE", "SRP1"])
        self.assertEqual(len(facts["protection"]["codeRanges"]), 32)
        self.assertEqual(facts["protection"]["codeRanges"][17],
                         dict(code=17, start=0x1FF000, end=0x1FFFFF))
        self.assertEqual(facts["protection"]["codeRanges"][25], dict(code=25, start=0, end=0xFFF))
        security = facts["security"]
        self.assertEqual((security["bytes"], security["readRegisterOpcode"], security["lockOpcode"]),
                         (512, "2B", "2F"))
        self.assertEqual((security["lockAddressBytes"], security["lockDataBytes"],
                          security["lockWriteEnableRequired"]), (0, 0, False))
        self.assertEqual(facts["quadProgram"]["38"]["laneWidths"], [1, 4, 4])
        self.assertEqual(facts["quadProgram"]["32"]["laneWidths"], [1, 1, 4])

    def test_fidelix_q16b_does_not_invent_a_suspend_status_bit(self):
        chip, record = self.chips["FM25Q16B"], self.reviews["FM25Q16B"]
        suspend = record["protocolFacts"]["suspendResume"]
        self.assertFalse(suspend["susBitLocationEstablished"])
        self.assertEqual((suspend["quadProgramOpcodeBySuspendProse"],
                          suspend["quadProgramOpcodeByDedicatedSection"]), ("33", "38"))
        self.assertFalse(any("SUS" in b for r in chip["statusRegisters"]["registers"] for b in r["bits"]))
        self.assertFalse(record["protocolFacts"]["writeEnable"]["descriptionAgreementResolved"])
        self.assertFalse(record["protocolFacts"]["statusWrite"]["secBitNumberEnumerationAgreementResolved"])
        self.assertFalse(record["protocolFacts"]["erase"]["block64KTimingSymbolAgreementResolved"])
        self.assertEqual(len(record["remainingFields"]), 5)

    def test_exact_exel_siemens_ucun_searches_do_not_promote_pending_entries(self):
        models = ["XL93C76", "XL93LC76", "XL93C86", "XL93LC86"]
        models += [prefix + suffix for prefix in ("SLA", "SLE")
                   for suffix in ("25010", "25020", "25040", "25080", "25160", "25320")]
        models += ["UC25HQ80", "UC25HQ16", "UC25HQ32",
                   "UC25WQ40", "UC25WQ80", "UC25WQ16", "UC25WQ32"]
        for model in models:
            with self.subTest(model=model):
                record = self.reviews[model]
                self.assertEqual(record["status"], "pending")
                self.assertFalse(record.get("verifiedValues"))
                exact = [a for a in record["sourceAttempts"] if a.get("model") == model and
                         a.get("url") == "https://datasheet4u.com/share_search.php?sWord=" + model]
                self.assertTrue(exact)
                self.assertFalse(exact[-1]["appliedToCatalog"])


if __name__ == "__main__":
    unittest.main()
