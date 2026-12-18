using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

public static class CatalogChecks
{
    // Mutate the supplied catalog, never maintain a second embedded table of real chip data.
    public static void Run(string catalogPath)
    {
        ChipCatalog catalog = Load(catalogPath);
        AvrChipOptions Avr(string model) => catalog.SelectableChips.Single(c => c.Model == model).AvrOptions!;
        byte FuseMask(string model, string name) => AvrProgrammer.WritableMask(Avr(model).Registers.Single(r => r.Name == name));
        Require(Avr("ATtiny13").EepromWriteDelayMs == 10 && Avr("ATmega128RFA1").EepromWriteDelayMs == 13 &&
            Avr("ATmega2564RFR2").EepromWriteDelayMs == 13, "AVR EEPROM delay accounts for the device write cycle");
        Require(FuseMask("ATtiny13", "low") == 0x7F && FuseMask("ATmega16HVB", "low") == 0xDC &&
            FuseMask("ATmega128RFR2", "ext") == 0x07 && FuseMask("AT90S4433", "lock") == 0,
            "AVR ISP preserves protected oscillator, SPI enable, reserved and lock bits");
        Require(catalog.Chips.Count == 19 && catalog.ProfileCount == 5, "catalog contains nineteen reviewed protocol selections and five implemented protocols");
        Require(!new SpiNandBlockMarker(0, 0xFF, 0xFF, 0xFF, 0).IsBad &&
            new SpiNandBlockMarker(0, 0xFF, 0xFF, 0, 0).IsBad, "W25N01GV Rev R also checks the second spare marker");
        try
        {
            JsonSerializer.Deserialize<SpiNandBlockMarker>("""{"Block":0,"Main0":255,"Spare0":255,"EccStatus":0}""");
            throw new Exception("Accepted a NAND marker without the second spare byte.");
        }
        catch (JsonException) { }
        Require(catalog.SelectableChips.Count == 3185 &&
            catalog.SelectableChips.Take(catalog.Chips.Count).SequenceEqual(catalog.Chips) &&
            catalog.SelectableChips.Select(c => c.Key).Distinct().Count() == catalog.SelectableChips.Count &&
            catalog.SelectableChips.Select(c => (c.Bus, c.Model.Trim().ToUpperInvariant())).Distinct().Count() == catalog.SelectableChips.Count,
            "the chip array contains unique models and keys with programming profiles first");
        Require(!catalog.SelectableChips.Any(c => c.Bus == "PROG" || c.Key == "prog-opaque-flash-chip"),
            "selectable models contain only chip entries");
        Require(catalog.SelectableChips.Single(c => c.Model == "_93C46_8bits").Bus == "MICROWIRE",
            "93C46 is a single Microwire selection even when listed under two source buses");
        Require(catalog.SelectableChips.Single(c => c.Model == "_24C00").I2cEepromProtocol is
            { WordAddressBits: 4, BankAddressBits: 0, PinAddressBits: 0 }, "24C00 ignores all three chip-select bits");
        foreach (string bus in new[] { "SPI_NOR", "SPI_NAND", "I2C_EEPROM", "SPI_EEPROM", "MICROWIRE",
            "SPI_DATAFLASH", "SPI_FRAM", "SPI_MRAM", "I2C_FRAM", "AVR", "MCU", "PARALLEL", "LPC", "FWH", "LPC_FWH", "SPI_STACK" })
            Require(catalog.SelectableChips.Any(c => c.IsImported && c.Bus == bus), bus + " imported models are selectable");
        ChipEntry importedNor = catalog.SelectableChips.Single(c => c.IsImported && c.Model == "MX25L6433F");
        Require(importedNor.Manufacturer == "MACRONIX" && importedNor.IdText == "C22017" &&
            importedNor.CapacityBytes == 8388608 && importedNor.PageBytes == 256 && importedNor.VoltageText == "",
            "normalized chip fields supply selection parameters and preserve unknown voltage");
        foreach (string model in new[] { "F25L16PA", "F25L08QA", "F25L32QA", "F25L64QA" })
        {
            ChipEntry chip = catalog.SelectableChips.Single(candidate => candidate.Model == model);
            NorStatusProfile status = NorStatusProfile.FromCatalog(catalog, chip);
            Require(!status.CanWriteProtection && chip.StatusRegisters!.WriteCommands.Count == 0 &&
                status.Registers.All(register => register.EditableMask == 0 && register.ReadOnlyMask == 0xFF),
                model + " permits status reads with an executor that inserts RDSR after WREN");
        }
        Require(catalog.SelectableChips.Any(c => c.Model == "ATtiny12" && c.IdText == "1E9005" &&
                c.CapacityBytes == 1024 && c.PageBytes == 1) &&
            catalog.SelectableChips.Any(c => c.Model == "ATO25D1GA" && c.Bus == "SPI_NAND" && c.CapacityBytes == 134217728) &&
            catalog.SelectableChips.Any(c => c.Model == "AT45DB011B_page264" && c.PageBytes == 264 && c.Bus == "SPI_DATAFLASH") &&
            catalog.SelectableChips.Any(c => c.Model == "MX25L512" && c.IdText == "C22010"),
            "encrypted, XML and native database model parameters reach chip selection");
        ChipEntry unknownGeometry = catalog.SelectableChips.First(c => c.IsImported && c.CapacityBytes == 0 && c.PageBytes == 0);
        Require(unknownGeometry.CapacityText == "" && unknownGeometry.PageText == "" && unknownGeometry.VoltageText == "" &&
            !catalog.SelectableChips.Any(c => c.Model.StartsWith("default", StringComparison.OrdinalIgnoreCase)),
            "unknown values stay blank and status-register templates do not become chip models");
        Console.WriteLine($"Chip selection: {catalog.SelectableChips.Count:N0} entries across {catalog.SelectableChips.Select(c => c.Bus).Distinct().Count()} types.");
        Require(catalog.FilePath == Path.GetFullPath(catalogPath), "absolute catalog path");
        Require(catalog.Chips.All(c => c.WritesAllowed), "supported protocols are usable from validated protocol parameters");
        foreach (var (model, id, capacity) in new (string, string, long)[]
        {
            ("W25X10", "EF3011", 131072),
            ("W25X20", "EF3012", 262144),
            ("W25X40", "EF3013", 524288),
            ("W25X80", "EF3014", 1048576),
            ("GD25Q20C", "C84012", 262144),
            ("GD25Q40C", "C84013", 524288),
            ("GD25Q16C", "C84015", 2097152),
            ("GD25Q32C", "C84016", 4194304),
            ("GD25Q64C", "C84017", 8388608),
            ("W25Q128BV", "EF4018", 16777216),
        })
        {
            ChipEntry chip = catalog.Chips.Single(chip => chip.Model == model);
            Require(chip.WritesAllowed && chip.CapacityBytes == capacity && chip.PageBytes == 256 &&
                chip.HasExactIdMatch(Convert.FromHexString(id)) && catalog.MatchNorJedecId(Convert.FromHexString(id)).Contains(chip) &&
                chip.EraseTypes.SequenceEqual([new NorEraseType(65536, 0xD8, 8000)]) &&
                NorProgramProfile.FromCatalog(catalog, chip).ReadCommand == NorReadCommand.Read03,
                model + " uses reviewed SNANDer geometry, exact ID candidates and the implemented memory executor");
        }
        var root = JsonNode.Parse(File.ReadAllText(catalogPath))!.AsObject();
        JsonObject selectionFixture = root["chips"]!.AsArray().First(chip => chip!["profile"] is null)!.DeepClone().AsObject();
        JsonObject i2cFixture = root["chips"]!.AsArray().First(chip => chip!["i2cRead"] is not null)!.DeepClone().AsObject();
        JsonObject avrFixture = root["chips"]!.AsArray().Single(chip => chip!["model"]!.GetValue<string>() == "ATmega128RFA1")!.DeepClone().AsObject();
        JsonObject sourcedSelectionFixture = root["chips"]!.AsArray().Single(chip => chip!["model"]!.GetValue<string>() == "GPR25L161B")!.DeepClone().AsObject();
        Require(root["chips"]!.AsArray().Count == catalog.SelectableChips.Count,
            "every selectable model is declared directly in the chip array");
        // Keep mutation fixtures focused on the original protocol representatives; additions are checked above.
        while (root["chips"]!.AsArray().Count > 8) root["chips"]!.AsArray().RemoveAt(8);
        JsonArray originalChips = root["chips"]!.AsArray();
        int nor = FindBus(originalChips, "SPI_NOR"), nand = FindBus(originalChips, "SPI_NAND"), eeprom = FindBus(originalChips, "I2C_EEPROM");
        string norProfile = originalChips[nor]!["profile"]!.GetValue<string>();
        string nandProfile = originalChips[nand]!["profile"]!.GetValue<string>();
        string eepromProfile = originalChips[eeprom]!["profile"]!.GetValue<string>();
        byte[] response = Convert.FromHexString(originalChips[nor]!["idMatch"]![0]!["value"]!.GetValue<string>());
        Require(catalog.Match(norProfile, response).Count == 1, "normal ID match");
        Require(catalog.MatchNorJedecId(response).Count == 1, "JEDEC 9F matches only compatible SPI NOR candidates");
        ChipEntry norEntry = catalog.MatchNorJedecId(response).Single();
        Require(norEntry.ReadOpcode == root["protocolProfiles"]![norProfile]!["parameters"]!["readOpcode"]!.GetValue<string>() &&
            norEntry.AddressStrategy == root["protocolProfiles"]![norProfile]!["parameters"]!["addressStrategy"]!.GetValue<string>() &&
            norEntry.ClockHz == originalChips[nor]!["clockHz"]!.GetValue<int>() &&
            norEntry.NorProtocol is { ProgramOpcode: 0x02, WriteEnableOpcode: 0x06, ReadStatusOpcode: 0x05,
                BusyMask: 0x01, WelMask: 0x02, ProgramTimeoutMs: 100 } &&
            norEntry.EraseTypes.Count == 3 && norEntry.EraseTypes[0] == new NorEraseType(4096, 0x20, 2000),
            "complete NOR programming metadata projects from the frozen catalog");
        Require(catalog.MatchNorJedecId(new byte[] { 0xEF, 0xAA, 0x21 }).Count == 0,
            "a same-length NAND ID is not offered as a NOR candidate");
        Require(catalog.MatchNorJedecId(new byte[] { 0xEF, 0x40 }).Count == 0,
            "JEDEC candidate matching rejects short responses");
        ChipEntry w25q32 = catalog.Chips.Single(c => c.Model == "W25Q32BV");
        Require(w25q32.ManualIdSelection && w25q32.WritesAllowed && w25q32.CapacityBytes == 4L << 20 &&
            w25q32.PageBytes == 256 && w25q32.ClockHz == 30000000 && w25q32.NorStatusProtocol is null &&
            w25q32.EraseTypes.SequenceEqual([new NorEraseType(4096, 0x20, 2000),
                new NorEraseType(32768, 0x52, 4000), new NorEraseType(65536, 0xD8, 8000)]),
            "W25Q32BV exposes only its reviewed bounded NOR geometry and requires manual model selection");
        NorStatusProfile q32Status = NorStatusProfile.FromCatalog(catalog, w25q32);
        Require(q32Status.EditorProtocol is { Strategy: "w25q32bv-status-v1", ManualTargetConfirmation: true,
                RegisterCount: 2, VolatileWrite: false } && q32Status.Registers.Select(register => register.ReadOpcode)
                .SequenceEqual(new byte[] { 0x05, 0x35 }) &&
            q32Status.Registers[0].Fields.Where(field => field.Key is "WEL" or "BUSY")
                .All(field => !field.Editable),
            "manually selected W25Q32BV enables only its reviewed nonvolatile SR1/SR2 layout");
        Require(catalog.MatchNorJedecId([0xEF, 0x40, 0x16]).Count == 0 &&
            catalog.Match(w25q32.ProfileName, [0xEF, 0x40, 0x16]).Count == 0,
            "shared EF4016 never auto-selects the manually selected W25Q32BV entry");
        NorStatusProfile gd80Status = NorStatusProfile.FromCatalog(catalog, catalog.Chips.Single(chip => chip.Model == "GD25Q80C"));
        Require(gd80Status.EditorProtocol.Idle2Mask == 0x80, "GD25Q80C status writes require SUS to be clear");
        foreach (var (key, mask) in new (string, byte)[] { ("HPF", 0x20), ("SUS", 0x80) })
        {
            NorStatusRegisterDescriptor register = gd80Status.Registers[1];
            NorStatusFieldDescriptor field = register.Fields.Single(field => field.Key == key);
            Require(field.Mask == mask && !field.Editable && !field.OneTimeProgrammable &&
                (register.ReadOnlyMask & mask) == mask, "GD25Q80C " + key + " remains read-only");
        }
        Require(catalog.Match(norProfile, Array.Empty<byte>()).Count == 0, "wrong response length must not match");
        Require(catalog.Match(norProfile, new byte[response.Length]).Count == 0, "floating zero response must not match");
        Require(catalog.Match(norProfile, Enumerable.Repeat((byte)255, response.Length).ToArray()).Count == 0, "floating FF response must not match");
        Require(catalog.Match(eepromProfile, new byte[] { 0x50 }).Count == 0, "ACK must never identify EEPROM");
        try { catalog.Match("self-test-unknown-profile", response); throw new Exception("unknown profile accepted"); }
        catch (ArgumentException) { }
        if (catalog.Chips is IList<ChipEntry> list)
        {
            try { list[0] = catalog.Chips[0]; throw new Exception("catalog collection is mutable"); }
            catch (NotSupportedException) { }
        }

        string temp = Path.Combine(Path.GetTempPath(), "Ch347CatalogChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string candidatePath = Path.Combine(temp, "chips.json");
        int checks = 0;
        try
        {
            void BadRaw(string label, string json)
            {
                File.WriteAllText(candidatePath, json);
                try { Load(candidatePath); }
                catch (JsonException) { checks++; return; }
                catch (InvalidDataException error)
                {
                    Require(error.Message.StartsWith('$'), label + " should report a JSON path");
                    checks++;
                    return;
                }
                throw new Exception("accepted invalid catalog: " + label);
            }
            void Bad(string label, Action<JsonObject> mutate)
            {
                JsonObject copy = root.DeepClone().AsObject();
                mutate(copy);
                BadRaw(label, copy.ToJsonString());
            }
            void BadValue(string label, JsonNode? value, params object[] path)
                => Bad(label, copy => Set(copy, path, value?.DeepClone()));
            ChipCatalog Good(Action<JsonObject> mutate)
            {
                JsonObject copy = root.DeepClone().AsObject();
                mutate(copy);
                File.WriteAllText(candidatePath, copy.ToJsonString());
                ChipCatalog loaded = Load(candidatePath);
                checks++;
                return loaded;
            }

            BadRaw("malformed JSON", "{");
            BadRaw("NaN", "{\"value\":NaN}");
            BadRaw("Infinity", "{\"value\":Infinity}");
            BadRaw("duplicate escaped property", "{\"version\":1,\"\\u0076ersion\":1}");
            BadRaw("nested duplicate", "{\"nested\":{\"value\":1,\"value\":2}}");
            BadRaw("trailing comma", "{\"version\":1,}");
            BadValue("unknown root field", 1, "unexpected");
            ChipCatalog profilesOnly = Good(_ => { });
            Require(ReferenceEquals(profilesOnly.Chips, profilesOnly.SelectableChips), "profile-only catalog uses one collection");
            ChipCatalog withSelection = Good(c => c["chips"]!.AsArray().Add(selectionFixture.DeepClone()));
            ChipEntry selection = withSelection.SelectableChips.Single(chip => chip.Key == selectionFixture["key"]!.GetValue<string>());
            Require(selection.IsImported && !selection.WritesAllowed && selection.NorProtocol is null &&
                withSelection.Chips.Count == profilesOnly.Chips.Count &&
                withSelection.MatchNorJedecId(Convert.FromHexString(selection.IdText)).All(chip => chip.Key != selection.Key),
                "selection metadata never becomes an executable or auto-detected programming profile");
            ChipCatalog withSourcedSelection = Good(c => c["chips"]!.AsArray().Add(sourcedSelectionFixture.DeepClone()));
            ChipEntry sourcedSelection = withSourcedSelection.SelectableChips.Single(chip => chip.Model == "GPR25L161B");
            Require(sourcedSelection.IsImported && !sourcedSelection.WritesAllowed && sourcedSelection.IdText == "C22015" &&
                sourcedSelection.CapacityBytes == 2097152 && sourcedSelection.PageBytes == 256 &&
                withSourcedSelection.Chips.Count == profilesOnly.Chips.Count,
                "datasheet references are accepted on selection metadata without creating a programming profile");
            ChipCatalog withI2c = Good(c => c["chips"]!.AsArray().Add(i2cFixture.DeepClone()));
            ChipEntry i2cSelection = withI2c.SelectableChips.Single(chip => chip.Key == i2cFixture["key"]!.GetValue<string>());
            Require(i2cSelection.I2cEepromProtocol is { BankBitsLow: true } && i2cSelection.WritesAllowed &&
                I2cEepromReadProfile.FromCatalog(withI2c, i2cSelection).CapacityBytes == i2cSelection.CapacityBytes,
                "configured I2C features enable the validated read/write algorithm");
            _ = I2cEepromProgramProfile.FromCatalog(withI2c, i2cSelection, byteReadWrite: true);
            ChipCatalog readOnlyI2c = Good(c =>
            {
                JsonObject entry = i2cFixture.DeepClone().AsObject();
                entry.Remove("features");
                c["chips"]!.AsArray().Add(entry);
            });
            Require(!readOnlyI2c.SelectableChips.Single(chip => chip.Key == i2cSelection.Key).WritesAllowed,
                "I2C entries without configured programming features remain read-only");
            Require(Load(catalogPath).SelectableChips.Select(c => c.Key).SequenceEqual(catalog.SelectableChips.Select(c => c.Key)),
                "chip keys survive reload");
            void BadSelection(string label, Action<JsonObject> mutate, JsonObject? fixture = null)
                => Bad(label, c =>
                {
                    JsonObject chip = (fixture ?? selectionFixture).DeepClone().AsObject();
                    mutate(chip);
                    c["chips"]!.AsArray().Add(chip);
                });
            BadSelection("unknown selection field", chip => chip["parameters"] = new JsonObject());
            foreach (int delay in new[] { 9, 1001 })
                BadSelection("AVR EEPROM delay out of bounds", chip => chip["features"]!["avr"]!["eepromWriteDelayMs"] = delay, avrFixture);
            BadSelection("empty selection sources", chip => chip["source"] = new JsonArray(), sourcedSelectionFixture);
            BadSelection("selection sources require a datasheet", chip => chip["source"]![0]!["kind"] = "source-code", sourcedSelectionFixture);
            BadSelection("selection source kind is required", chip => chip["source"]![0]!.AsObject().Remove("kind"), sourcedSelectionFixture);
            foreach (string field in new[] { "details", "location" })
                foreach (string value in new[] { "", "  " })
                    BadSelection("empty selection source " + field, chip => chip["source"]![0]![field] = value, sourcedSelectionFixture);
            BadSelection("unknown selection source field", chip => chip["source"]![0]!["unexpected"] = true, sourcedSelectionFixture);
            JsonObject readOnlyStatusFixture = sourcedSelectionFixture.DeepClone().AsObject();
            JsonObject readOnlyStatus = readOnlyStatusFixture["statusRegisters"]!.AsObject();
            readOnlyStatus["writeCommands"] = new JsonArray();
            foreach (JsonNode? register in readOnlyStatus["registers"]!.AsArray())
            {
                register!["readOnlyMask"] = "FF";
                register["editableMask"] = "00";
                register["oneTimeMask"] = "00";
            }
            ChipCatalog withReadOnlyStatus = Good(c => c["chips"]!.AsArray().Add(readOnlyStatusFixture.DeepClone()));
            NorStatusProfile readOnlyStatusProfile = NorStatusProfile.FromCatalog(withReadOnlyStatus,
                withReadOnlyStatus.SelectableChips.Single(chip => chip.Key == sourcedSelection.Key));
            Require(!readOnlyStatusProfile.CanWriteProtection &&
                readOnlyStatusProfile.Registers.All(register => register.ReadOnlyMask == 0xFF),
                "read-only status registers require no write command");
            BadSelection("read-only status cannot declare editable bits", chip =>
            {
                chip["statusRegisters"]!["registers"]![0]!["readOnlyMask"] = "FB";
                chip["statusRegisters"]!["registers"]![0]!["editableMask"] = "04";
            }, readOnlyStatusFixture);
            JsonObject documentationStatusFixture = readOnlyStatusFixture.DeepClone().AsObject();
            documentationStatusFixture["statusRegisters"]!["protocol"] = "datasheet-only";
            ChipCatalog documentationStatusCatalog = Good(c => c["chips"]!.AsArray().Add(documentationStatusFixture.DeepClone()));
            try
            {
                _ = NorStatusProfile.FromCatalog(documentationStatusCatalog,
                    documentationStatusCatalog.SelectableChips.Single(chip => chip.Key == sourcedSelection.Key));
                throw new Exception("datasheet-only status execution accepted");
            }
            catch (NotSupportedException) { }
            BadSelection("datasheet-only status cannot declare writes", chip =>
                chip["statusRegisters"]!["writeCommands"] = new JsonArray(
                    new JsonObject { ["command"] = "01", ["registers"] = new JsonArray(0) }), documentationStatusFixture);
            BadSelection("datasheet-only status requires a datasheet", chip =>
                chip["statusRegisters"]!["source"] = "imported", documentationStatusFixture);
            Bad("GD25Q80C cannot omit the suspend check", c => c["chips"]!.AsArray()
                .Single(chip => chip!["model"]!.GetValue<string>() == "GD25Q80C")!["norStatusEditor"]!["idle2Mask"] = "00");
            BadSelection("negative selection capacity", chip => chip["geometry"]!["capacityBytes"] = -1);
            BadSelection("selection voltage", chip => chip["voltageMv"]!["selected"] = 999);
            BadSelection("selection ID mask", chip => chip["idMatch"]![0]!["mask"] = "00");
            BadSelection("duplicate selection key", chip => chip["key"] = root["chips"]![0]!["key"]!.DeepClone());
            BadSelection("incomplete programming profile", chip => chip["profile"] = norProfile);
            BadSelection("I2C read bus", chip => chip["bus"] = "SPI_NOR", i2cFixture);
            BadSelection("I2C read capacity", chip => chip["geometry"]!["capacityBytes"] = 17, i2cFixture);
            BadSelection("I2C missing address bit", chip => chip["i2cRead"]!["pinAddressBits"] = 2, i2cFixture);
            BadSelection("I2C read bank order", chip => chip["i2cRead"]!["bankBitsLow"] = false, i2cFixture);
            BadSelection("I2C read clock", chip => chip["clockHz"] = 2000000, i2cFixture);
            BadValue("unknown profile field", true, "protocolProfiles", norProfile, "unexpected");
            BadValue("unknown nested field", 1, "chips", nand, "nand", "badBlocks", "lut", "unexpected");
            BadValue("wrong version type", true, "version");
            BadValue("unknown version", 2, "version");
            BadValue("wrong schema", "other.json", "$schema");
            BadValue("unknown algorithm", "unimplemented-v9", "protocolProfiles", norProfile, "algorithm");
            BadValue("wrong bus type", 1, "protocolProfiles", norProfile, "bus");
            BadValue("unsafe matching", "first-match", "matchPolicy");
            BadValue("missing profile", "self-test-missing", "chips", nor, "profile");
            BadValue("bus mismatch", eepromProfile, "chips", nor, "profile");
            BadValue("boolean capacity", true, "chips", nor, "geometry", "capacityBytes");
            BadValue("null geometry", null, "chips", nor, "geometry");
            BadValue("oversized integer", 9007199254740992L, "chips", nor, "geometry", "capacityBytes");
            BadValue("page boundary", 257, "chips", nor, "geometry", "pageBytes");
            BadValue("erase boundary", 257, "chips", nor, "geometry", "eraseTypes", 0, "sizeBytes");
            BadValue("timeout", 0, "chips", nor, "timeoutsMs", "program");
            BadValue("voltage", 5500, "chips", nor, "voltageMv", "selected");
            BadValue("bad hex", "0xEF", "chips", nor, "idMatch", 0, "value");
            BadValue("lowercase hex", "ef", "protocolProfiles", norProfile, "readId", "opcode");
            BadValue("read-ID opcode aliases write-enable", "06", "protocolProfiles", norProfile, "readId", "opcode");
            BadValue("NOR read opcode aliases write-enable", "06", "protocolProfiles", norProfile, "parameters", "readOpcode");
            BadValue("erase opcode aliases write-enable", "06", "chips", nor, "geometry", "eraseTypes", 0, "opcode");
            BadValue("NAND ID opcode aliases feature-write", "1F", "protocolProfiles", nandProfile, "readId", "opcode");

            // Unique opcodes must not become safe just because the configuration calls them reads.
            foreach (string opcode in new[] { "00", "01", "04", "60", "C7", "B7", "E9" })
            {
                foreach (var (profile, fields) in new[]
                {
                    (norProfile, "readOpcode programOpcode writeEnableOpcode readStatusOpcode"),
                    (nandProfile, "pageReadOpcode readCacheOpcode programLoadOpcode programExecuteOpcode writeEnableOpcode readFeatureOpcode writeFeatureOpcode resetOpcode")
                })
                {
                    foreach (string field in fields.Split(' '))
                        BadValue($"{profile} {field} cannot be {opcode}", opcode,
                            "protocolProfiles", profile, "parameters", field);
                    BadValue($"{profile} ID cannot be {opcode}", opcode,
                        "protocolProfiles", profile, "readId", "opcode");
                }
                foreach (int chipIndex in new[] { nor, nand })
                    BadValue($"chip {chipIndex} erase cannot be {opcode}", opcode,
                        "chips", chipIndex, "geometry", "eraseTypes", 0, "opcode");
                BadValue($"NAND LUT cannot be {opcode}", opcode,
                    "chips", nand, "nand", "badBlocks", "lut", "readOpcode");
            }
            BadValue("NOR fast read has no dummy field in v1", "0B", "protocolProfiles", norProfile, "parameters", "readOpcode");
            BadValue("NOR quad program unsupported", "32", "protocolProfiles", norProfile, "parameters", "programOpcode");
            BadValue("3-byte NOR cannot use a 4-byte read", "13", "protocolProfiles", norProfile, "parameters", "readOpcode");
            BadValue("3-byte NOR cannot use a 4-byte program", "12", "protocolProfiles", norProfile, "parameters", "programOpcode");
            BadValue("3-byte NOR cannot use a 4-byte erase", "21", "chips", nor, "geometry", "eraseTypes", 0, "opcode");
            BadValue("erase opcode must match size", "D8", "chips", nor, "geometry", "eraseTypes", 0, "opcode");
            BadValue("NAND quad cache read unsupported", "6B", "protocolProfiles", nandProfile, "parameters", "readCacheOpcode");
            BadValue("NAND cache dummy budget", 2, "protocolProfiles", nandProfile, "parameters", "readCacheDummyBytes");
            BadValue("NAND ID dummy budget", 2, "protocolProfiles", nandProfile, "readId", "dummyBytes");
            Bad("NAND fast cache requires dummy", c =>
            {
                c["protocolProfiles"]![nandProfile]!["parameters"]!["readCacheOpcode"] = "0B";
                c["protocolProfiles"]![nandProfile]!["parameters"]!["readCacheDummyBytes"] = 0;
            });
            _ = Good(c => c["protocolProfiles"]![nandProfile]!["parameters"]!["readCacheOpcode"] = "0B");
            _ = Good(c => c["protocolProfiles"]![nandProfile]!["parameters"]!["readCacheDummyBytes"] = 0);
            _ = Good(c =>
            {
                c["protocolProfiles"]![nandProfile]!["readId"]!["method"] = "spi-opcode";
                c["protocolProfiles"]![nandProfile]!["readId"]!["dummyBytes"] = 0;
            });
            _ = Good(c =>
            {
                c["protocolProfiles"]![nandProfile]!["readId"]!["method"] = "spi-opcode-address";
                c["protocolProfiles"]![nandProfile]!["readId"]!["addressHex"] = "00";
                c["protocolProfiles"]![nandProfile]!["readId"]!["dummyBytes"] = 0;
            });
            Bad("NAND ID unsupported address", c =>
            {
                c["protocolProfiles"]![nandProfile]!["readId"]!["method"] = "spi-opcode-address";
                c["protocolProfiles"]![nandProfile]!["readId"]!["addressHex"] = "01";
                c["protocolProfiles"]![nandProfile]!["readId"]!["dummyBytes"] = 0;
            });

            void FourByteNor(JsonObject c)
            {
                JsonNode p = c["protocolProfiles"]![norProfile]!["parameters"]!;
                p["addressStrategy"] = "4-byte-opcodes";
                p["readOpcode"] = "13";
                p["programOpcode"] = "12";
                string[] opcodes = { "21", "5C", "DC" };
                foreach (JsonNode? chip in c["chips"]!.AsArray().Where(item => item!["bus"]!.GetValue<string>() == "SPI_NOR" &&
                             item["profile"]!.GetValue<string>() == norProfile))
                {
                    JsonNode g = chip!["geometry"]!;
                    g["capacityBytes"] = 32L << 20;
                    for (int i = 0; i < opcodes.Length; i++) g["eraseTypes"]![i]!["opcode"] = opcodes[i];
                    chip.AsObject().Remove("norStatusEditor");
                    chip.AsObject().Remove("norStatus");
                    chip.AsObject().Remove("statusRegisters");
                }
            }
            ChipCatalog fourByteCatalog = Good(FourByteNor);
            Require(fourByteCatalog.Chips.All(c => c.WritesAllowed) &&
                fourByteCatalog.Chips[nor].NorProtocol is { AddressStrategy: "4-byte-opcodes", ReadOpcode: 0x13, ProgramOpcode: 0x12 } &&
                fourByteCatalog.Chips[nor].EraseTypes[0] == new NorEraseType(4096, 0x21, 2000),
                "dedicated 4-byte command table is exposed with supported programming protocols");
            Bad("4-byte strategy cannot keep 3-byte commands", c => c["protocolProfiles"]![norProfile]!["parameters"]!["addressStrategy"] = "4-byte-opcodes");
            foreach (var (field, opcode) in new[] { ("readOpcode", "03"), ("programOpcode", "02") })
                Bad($"4-byte NOR mixed {field}", c =>
                {
                    FourByteNor(c);
                    c["protocolProfiles"]![norProfile]!["parameters"]![field] = opcode;
                });
            for (int i = 0; i < 3; i++)
            {
                int eraseIndex = i;
                Bad($"4-byte NOR mixed erase {i}", c =>
                {
                    FourByteNor(c);
                    c["chips"]![nor]!["geometry"]!["eraseTypes"]![eraseIndex]!["opcode"] =
                        originalChips[nor]!["geometry"]!["eraseTypes"]![eraseIndex]!["opcode"]!.DeepClone();
                });
            }
            void LegacyNorId(JsonObject c)
            {
                JsonArray chips = c["chips"]!.AsArray();
                chips.Remove(chips.Single(item => item!["model"]!.GetValue<string>() == "GD25Q80C"));
                JsonNode rid = c["protocolProfiles"]![norProfile]!["readId"]!;
                rid["method"] = "spi-opcode-address";
                rid["opcode"] = "90";
                rid["addressHex"] = "000000";
                rid["lengthBytes"] = 2;
                c["chips"]![nor]!["idMatch"]![0]!["value"] = Convert.ToHexString(response[..2]);
                c["chips"]![nor]!["idMatch"]![0]!["mask"] = "FFFF";
                JsonNode w25q32 = c["chips"]!.AsArray().Single(chip => chip!["model"]!.GetValue<string>() == "W25Q32BV")!;
                w25q32["idMatch"]![0]!["value"] = "EF40";
                w25q32["idMatch"]![0]!["mask"] = "FFFF";
                foreach (JsonNode? chip in c["chips"]!.AsArray().Where(chip => chip!["bus"]!.GetValue<string>() == "SPI_NOR"))
                {
                    chip!.AsObject().Remove("norStatus");
                    chip.AsObject().Remove("norStatusEditor");
                    chip.AsObject().Remove("statusRegisters");
                }
            }
            Require(Good(LegacyNorId).Match(norProfile, response[..2]).Count == 1, "allowed legacy ID framing");
            ChipCatalog extendedId = Good(c =>
            {
                JsonArray chips = c["chips"]!.AsArray();
                chips.Remove(chips.Single(item => item!["model"]!.GetValue<string>() == "GD25Q80C"));
                c["protocolProfiles"]![norProfile]!["readId"]!["lengthBytes"] = 4;
                c["chips"]![nor]!["idMatch"]![0]!["value"] = "EF401700";
                c["chips"]![nor]!["idMatch"]![0]!["mask"] = "FFFFFFFF";
                JsonNode w25q32 = c["chips"]!.AsArray().Single(chip => chip!["model"]!.GetValue<string>() == "W25Q32BV")!;
                w25q32["idMatch"]![0]!["value"] = "EF401600";
                w25q32["idMatch"]![0]!["mask"] = "FFFFFFFF";
                foreach (JsonNode? chip in c["chips"]!.AsArray().Where(chip => chip!["bus"]!.GetValue<string>() == "SPI_NOR"))
                {
                    chip!.AsObject().Remove("norStatus");
                    chip.AsObject().Remove("norStatusEditor");
                    chip.AsObject().Remove("statusRegisters");
                }
            });
            Require(extendedId.MatchNorJedecId(response).Count == 0,
                "three-byte JEDEC matcher skips profiles with longer ID transactions");
            Bad("legacy NOR ID address", c =>
            {
                LegacyNorId(c);
                c["protocolProfiles"]![norProfile]!["readId"]!["addressHex"] = "000001";
            });
            BadValue("legacy NOR ID cannot use JEDEC framing", "90", "protocolProfiles", norProfile, "readId", "opcode");
            BadValue("mask length", "FF", "chips", nor, "idMatch", 0, "mask");
            BadValue("zero mask", new string('0', response.Length * 2), "chips", nor, "idMatch", 0, "mask");
            BadValue("floating zero ID", new string('0', response.Length * 2), "chips", nor, "idMatch", 0, "value");
            BadValue("floating FF ID", new string('F', response.Length * 2), "chips", nor, "idMatch", 0, "value");
            Bad("value outside mask", c =>
            {
                byte[] noncanonicalMask = Enumerable.Repeat((byte)255, response.Length).ToArray();
                noncanonicalMask[Array.FindIndex(response, b => b != 0)] = 0;
                c["chips"]![nor]!["idMatch"]![0]!["mask"] = Convert.ToHexString(noncanonicalMask);
            });
            Bad("duplicate chip key", c => c["chips"]![eeprom]!["key"] = c["chips"]![nor]!["key"]!.DeepClone());
            Bad("duplicate ID rule", c => c["chips"]![nor]!["idMatch"]!.AsArray().Add(c["chips"]![nor]!["idMatch"]![0]!.DeepClone()));
            Bad("duplicate erase type", c => c["chips"]![nor]!["geometry"]!["eraseTypes"]!.AsArray().Add(c["chips"]![nor]!["geometry"]!["eraseTypes"]![0]!.DeepClone()));
            BadValue("missing sources", new JsonArray(), "chips", nor, "source");
            BadValue("whitespace source", "  ", "chips", nor, "source", 0, "details");
            BadValue("NAND capacity", 1, "chips", nand, "geometry", "blocksPerDie");
            BadValue("NAND planes", 2, "chips", nand, "geometry", "planesPerDie");
            BadValue("NAND overflow", 9007199254740991L, "chips", nand, "geometry", "pagesPerBlock");
            BadValue("OOB overlap", 0, "chips", nand, "nand", "oob", "freeRegions", 0, "offset");
            BadValue("OOB marker not reserved", 2, "chips", nand, "nand", "badBlocks", "markers", 1, "offset");
        BadValue("W25N01GV incomplete OOB marker", 1, "chips", nand, "nand", "badBlocks", "markers", 1, "length");
            BadValue("main marker out of bounds", 9007199254740991L, "chips", nand, "nand", "badBlocks", "markers", 0, "offset");
            BadValue("NAND scan page", 9007199254740991L, "chips", nand, "nand", "badBlocks", "scanPages", 0);
            Bad("duplicate NAND scan page", c => c["chips"]![nand]!["nand"]!["badBlocks"]!["scanPages"]!.AsArray().Add(0));
            BadValue("ECC incomplete", new JsonArray("20"), "chips", nand, "nand", "ecc", "uncorrectableValues");
            BadValue("ECC overlapping status", new JsonArray("00"), "chips", nand, "nand", "ecc", "correctedValues");
            BadValue("overlapping status flags", "01", "protocolProfiles", nandProfile, "parameters", "welMask");
            BadValue("I2C capacity", 65536, "chips", eeprom, "geometry", "capacityBytes");
            BadValue("I2C fake ID", new JsonArray(new JsonObject { ["value"] = "50", ["mask"] = "FF" }), "chips", eeprom, "idMatch");
            BadValue("I2C overlapping address bits", 81, "protocolProfiles", eepromProfile, "parameters", "baseAddress7Bit");
            BadValue("I2C unknown strategy", "arbitrary", "protocolProfiles", eepromProfile, "parameters", "addressStrategy");
            Bad("missing required field", c => c["chips"]![nor]!.AsObject().Remove("manufacturer"));
            int w25q32Index = Array.FindIndex(root["chips"]!.AsArray().ToArray(), c => c!["model"]!.GetValue<string>() == "W25Q32BV");
            Bad("W25Q32BV cannot auto-select", c => c["chips"]![w25q32Index]!.AsObject().Remove("manualIdSelection"));
            BadValue("manual ID marker must be true", false, "chips", w25q32Index, "manualIdSelection");
            Bad("manual ID chip cannot expose status writes", c => c["chips"]![w25q32Index]!["norStatus"] =
                c["chips"]![nor]!["norStatus"]!.DeepClone());

            // Test lexical integer rules rather than JsonNode's numeric formatting.
            string normal = root.ToJsonString();
            BadRaw("decimal version", normal.Replace("\"version\":1", "\"version\":1.0", StringComparison.Ordinal));
            BadRaw("exponent version", normal.Replace("\"version\":1", "\"version\":1e0", StringComparison.Ordinal));

            ChipCatalog overlapping = Good(c =>
            {
                JsonNode alias = c["chips"]![nor]!.DeepClone();
                alias["key"] = "self-test-alias";
                c["chips"]!.AsArray().Add(alias);
            });
            Require(overlapping.Match(norProfile, response).Count == 2, "all shared-ID candidates must survive, never first-match");
            Require(catalog.Chips.Count == 19 && catalog.Match(norProfile, response).Count == 1, "reload must not mutate an existing snapshot");

            byte[] partialMask = Enumerable.Repeat((byte)255, response.Length).ToArray();
            byte[] maskedValue = response.ToArray(), changedResponse = response.ToArray();
            partialMask[^1] = 0;
            maskedValue[^1] = 0;
            changedResponse[^1] ^= 255;
            ChipCatalog masked = Good(c =>
            {
                c["chips"]![nor]!["idMatch"]![0]!["mask"] = Convert.ToHexString(partialMask);
                c["chips"]![nor]!["idMatch"]![0]!["value"] = Convert.ToHexString(maskedValue);
                foreach (string field in new[] { "norStatus", "norStatusEditor", "statusRegisters" })
                    c["chips"]![nor]!.AsObject().Remove(field);
            });
            Require(masked.Match(norProfile, changedResponse).Count == 1, "matching must apply the mask");

            ChipCatalog snapshot = Good(_ => { });
            File.Delete(candidatePath);
            Require(snapshot.Match(norProfile, response).Count == 1, "snapshot must not retain a live file or disposed JSON document");
        }
        finally { Directory.Delete(temp, recursive: true); }
        Console.WriteLine($"Catalog checks passed ({checks} generated cases; no hardware access).");
    }

    internal static ChipCatalog Load(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
        try
        {
            var lengths = (Dictionary<string, int>)typeof(ChipCatalog).Assembly.GetType("FlashProgrammer.Chips.CatalogValidator")!
                .GetMethod("Validate", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [document.RootElement])!;
            return (ChipCatalog)typeof(ChipCatalog).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
                .Invoke([Path.GetFullPath(path), string.Empty, document.RootElement, lengths]);
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static void Set(JsonNode root, object[] path, JsonNode? value)
    {
        JsonNode parent = root;
        foreach (object segment in path[..^1]) parent = segment is int index ? parent[index]! : parent[(string)segment]!;
        if (path[^1] is int lastIndex) parent[lastIndex] = value;
        else parent[(string)path[^1]] = value;
    }

    private static int FindBus(JsonArray chips, string bus)
    {
        for (int i = 0; i < chips.Count; i++) if (chips[i]!["bus"]!.GetValue<string>() == bus) return i;
        throw new Exception("example missing bus: " + bus);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception("Catalog check failed: " + message);
    }
}
