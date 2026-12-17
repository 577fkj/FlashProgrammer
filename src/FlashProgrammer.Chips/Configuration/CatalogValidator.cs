using System.Text.Json;
using System.Text.RegularExpressions;

namespace FlashProgrammer.Chips;

// Purpose-built v1 contract checker with bounded command allowlists; not a general JSON Schema engine.
internal static partial class CatalogValidator
{
    private const long MaxInteger = 9007199254740991;
    private const string NandOpcodes = "pageReadOpcode readCacheOpcode programLoadOpcode programExecuteOpcode writeEnableOpcode readFeatureOpcode writeFeatureOpcode resetOpcode statusRegister";
    private const string NandFlags = "busyMask welMask programFailMask eraseFailMask";

    internal static Dictionary<string, int> Validate(JsonElement root)
    {
        RejectDuplicateProperties(root, "$");
        Object(root, "$", "$schema version matchPolicy protocolProfiles chips");
        Is(root.GetProperty("$schema"), "$.$schema", "./chips.schema.json");
        Number(root.GetProperty("version"), "$.version", 1, 1);
        Is(root.GetProperty("matchPolicy"), "$.matchPolicy", "all-candidates-manual-confirm");
        JsonElement profiles = root.GetProperty("protocolProfiles");
        Need(profiles.ValueKind == JsonValueKind.Object, "$.protocolProfiles", "expected a nonempty object");
        var lengths = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (JsonProperty property in profiles.EnumerateObject())
        {
            string path = At("$.protocolProfiles", property.Name);
            Name(property.Name, path);
            lengths.Add(property.Name, CheckProfile(property.Value, path));
        }
        Need(lengths.Count > 0, "$.protocolProfiles", "at least one profile is required");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (JsonElement chip in Items(root.GetProperty("chips"), "$.chips", 1))
        {
            string path = $"$.chips[{index++}]";
            if (chip.ValueKind == JsonValueKind.Object && chip.TryGetProperty("profile", out _))
                CheckChip(chip, profiles, lengths, keys, path);
            else CheckSelectionChip(chip, keys, path);
            if (chip.TryGetProperty("statusRegisters", out JsonElement status))
            {
                string bus = chip.GetProperty("bus").GetString()!;
                CheckStatusDefinition(status, bus, At(path, "statusRegisters"));
                if (bus == "SPI_NOR")
                {
                    Need(chip.TryGetProperty("norStatusEditor", out JsonElement editor)
                        ? status.GetProperty("protocol").GetString() == editor.GetProperty("strategy").GetString()
                        : status.GetProperty("protocol").GetString() is "catalog-status-v1" or "datasheet-only",
                        At(path, "statusRegisters.protocol"), "status definition and editor must use the same protocol");
                    if (editor.ValueKind == JsonValueKind.Object)
                    {
                        JsonElement definitions = status.GetProperty("registers"), registers = editor.GetProperty("registers");
                        Need(definitions.GetArrayLength() == registers.GetArrayLength(), At(path, "statusRegisters.registers"),
                            "status definition and editor must contain the same registers");
                        for (int i = 0; i < registers.GetArrayLength(); i++)
                        {
                            foreach (string property in new[] { "index", "name", "readOnlyMask", "editableMask", "oneTimeMask" })
                                Need(definitions[i].GetProperty(property).ToString() == registers[i].GetProperty(property).ToString(),
                                    At(path, "statusRegisters.registers"), "status definition and editor register properties must match");
                            Need(definitions[i].GetProperty("readCommand").GetString() == registers[i].GetProperty("readOpcode").GetString() &&
                                definitions[i].GetProperty("readLength").GetInt32() == 1 && definitions[i].GetProperty("readByteIndex").GetInt32() == 0,
                                At(path, "statusRegisters.registers"), "status definition and editor read commands must match");
                        }
                    }
                }
            }
            if (chip.TryGetProperty("features", out JsonElement features)) CheckFeatures(chip, features, At(path, "features"));
        }
        return lengths;
    }

    private static void CheckSelectionChip(JsonElement chip, HashSet<string> keys, string path)
    {
        Object(chip, path, "key manufacturer model bus idMatch geometry voltageMv clockHz", "i2cRead statusRegisters features source");
        string key = Name(Text(chip.GetProperty("key"), At(path, "key")), At(path, "key"));
        Need(keys.Add(key), At(path, "key"), $"duplicate chip key '{key}'");
        foreach (string field in Words("manufacturer model bus")) Text(chip.GetProperty(field), At(path, field));
        string gp = At(path, "geometry");
        JsonElement geometry = chip.GetProperty("geometry");
        Object(geometry, gp, "capacityBytes pageBytes");
        long capacity = N(geometry, "capacityBytes", gp, 0), page = N(geometry, "pageBytes", gp, 0);
        Need(capacity == 0 || page <= capacity, gp, "page size exceeds capacity");
        string vp = At(path, "voltageMv");
        Object(chip.GetProperty("voltageMv"), vp, "selected");
        long voltage = N(chip.GetProperty("voltageMv"), "selected", vp, 0, 5500);
        Need(voltage == 0 || voltage >= 1000, vp, "voltage must be unknown or at least 1000 mV");
        N(chip, "clockHz", path, 0, 100000000);
        if (chip.TryGetProperty("source", out _)) CheckSources(chip, path);
        int index = 0;
        foreach (JsonElement match in Items(chip.GetProperty("idMatch"), At(path, "idMatch")))
        {
            string mp = $"{path}.idMatch[{index++}]";
            Object(match, mp, "value mask");
            byte[] value = Hex(match.GetProperty("value"), At(mp, "value"));
            byte[] mask = Hex(match.GetProperty("mask"), At(mp, "mask"));
            Need(value.Length == mask.Length && mask.All(b => b == 255), mp, "selection IDs require an exact mask");
        }
        if (chip.TryGetProperty("i2cRead", out JsonElement read))
        {
            string rp = At(path, "i2cRead");
            string bus = chip.GetProperty("bus").GetString()!;
            Need(bus is "I2C_EEPROM" or "I2C_SPD", rp, "I2C read parameters require I2C EEPROM or SPD");
            Object(read, rp, "baseAddress7Bit wordAddressBytes wordAddressBits bankAddressBits pinAddressBits writeCompletion writeCycleTimeoutMs bankBitsLow",
                "controlByteAddressBits pageSelectStrategy");
            bool pageSelect = read.TryGetProperty("pageSelectStrategy", out JsonElement selection);
            if (pageSelect)
            {
                Is(selection, At(rp, "pageSelectStrategy"), "spd-256");
                Need(bus == "I2C_SPD" && !read.TryGetProperty("controlByteAddressBits", out _), rp,
                    "SPD page selection requires a separate word address");
                Need(capacity == 512 && page == 16, rp, "SPD page selection requires two 256-byte windows and 16-byte writes");
                N(read, "wordAddressBytes", rp, 1, 1);
                N(read, "wordAddressBits", rp, 8, 8);
                N(read, "bankAddressBits", rp, 0, 0);
                N(read, "pinAddressBits", rp, 3, 3);
            }
            if (read.TryGetProperty("controlByteAddressBits", out _))
            {
                N(read, "controlByteAddressBits", rp, 7, 7);
                foreach (string field in Words("baseAddress7Bit wordAddressBytes wordAddressBits bankAddressBits pinAddressBits"))
                    N(read, field, rp, 0, 0);
                Need(capacity == 128, rp, "control-byte addressing requires a 128-byte array");
            }
            else
            {
                N(read, "baseAddress7Bit", rp, 0x50, 0x50);
                long width = N(read, "wordAddressBytes", rp, 1, 2), bits = N(read, "wordAddressBits", rp, 4, 16);
                long banks = N(read, "bankAddressBits", rp, 0, 3), pins = N(read, "pinAddressBits", rp, 0, 3);
                bool ignoresAddressPins = capacity == 16 && banks == 0 && pins == 0;
                Need(bits <= width * 8 && (banks + pins == 3 || ignoresAddressPins) && capacity <= 65536 &&
                    capacity == (1L << (int)(bits + banks)) * (pageSelect ? 2 : 1), rp, "I2C address capacity mismatch");
            }
            Is(read.GetProperty("writeCompletion"), At(rp, "writeCompletion"), "ack-poll");
            N(read, "writeCycleTimeoutMs", rp, 1, 1000);
            Need(read.GetProperty("bankBitsLow").ValueKind == JsonValueKind.True, At(rp, "bankBitsLow"), "bank bits must occupy low address bits");
            N(chip, "clockHz", path, 1000, 1000000);
        }
    }

    private static int CheckProfile(JsonElement profile, string path)
    {
        Object(profile, path, "bus algorithm readId parameters");
        string bus = Text(profile.GetProperty("bus"), At(path, "bus"));
        string? algorithm = bus switch
        {
            "SPI_NOR" => "spi-nor-uniform-v1",
            "SPI_NAND" => "spi-nand-cache-v1",
            "I2C_EEPROM" => "i2c-eeprom-banked-v1",
            "SPI_EEPROM" => "25lc256-spi-v1",
            "MICROWIRE" => "93lc46b-x16-v1",
            _ => null
        };
        Need(algorithm is not null, At(path, "bus"), "unknown bus");
        Is(profile.GetProperty("algorithm"), At(path, "algorithm"), algorithm!);
        JsonElement rid = profile.GetProperty("readId"), p = profile.GetProperty("parameters");
        string rp = At(path, "readId"), pp = At(path, "parameters");
        if (bus is "SPI_EEPROM" or "MICROWIRE")
        {
            CheckSerialEepromProfile(bus, rid, p, rp, pp);
            return 0;
        }
        if (bus == "I2C_EEPROM")
        {
            Object(rid, rp, "method");
            Is(rid.GetProperty("method"), At(rp, "method"), "manual");
            Object(p, pp, "addressStrategy baseAddress7Bit wordAddressBytes wordAddressBits bankAddressBits pinAddressBits writeCompletion");
            Is(p.GetProperty("addressStrategy"), At(pp, "addressStrategy"), "word-plus-control-bits");
            Is(p.GetProperty("writeCompletion"), At(pp, "writeCompletion"), "ack-poll");
            long address = N(p, "baseAddress7Bit", pp, 8, 119);
            long width = N(p, "wordAddressBytes", pp, 1, 2);
            long bits = N(p, "wordAddressBits", pp, 1, 16);
            long banks = N(p, "bankAddressBits", pp, 0, 3);
            long pins = N(p, "pinAddressBits", pp, 0, 3);
            Need(bits <= checked(width * 8) && banks + pins <= 3, pp, "incompatible I2C address widths");
            long variable = (1L << (int)(banks + pins)) - 1;
            Need((address & variable) == 0 && (address | variable) <= 119, pp, "I2C base overlaps variable or reserved address bits");
            return 0;
        }
        Object(rid, rp, "method opcode addressHex dummyBytes lengthBytes");
        Octet(rid.GetProperty("opcode"), At(rp, "opcode"));
        byte[] addressBytes = Hex(rid.GetProperty("addressHex"), At(rp, "addressHex"), 0, 4);
        long dummy = N(rid, "dummyBytes", rp, 0, 4);
        int length = (int)N(rid, "lengthBytes", rp, 1, 16);
        string method = Text(rid.GetProperty("method"), At(rp, "method"));
        Need((method == "spi-opcode" && addressBytes.Length == 0 && dummy == 0)
             || (method == "spi-opcode-address" && addressBytes.Length > 0 && dummy == 0)
             || (method == "spi-opcode-dummy" && addressBytes.Length == 0 && dummy > 0), rp, "inconsistent or unsupported read-ID method/prefix");
        if (bus == "SPI_NOR")
        {
            Object(p, pp, "addressStrategy readOpcode programOpcode writeEnableOpcode readStatusOpcode busyMask welMask");
            string strategy = Choice(p.GetProperty("addressStrategy"), At(pp, "addressStrategy"), "3-byte", "4-byte-opcodes");
            foreach (string field in Words("readOpcode programOpcode writeEnableOpcode readStatusOpcode"))
                Octet(p.GetProperty(field), At(pp, field));
            Flags(p, "busyMask welMask", pp);
            ValidateNorOpcodeSemantics(p, rid, addressBytes, dummy, length, method, strategy, rp, pp);
        }
        else
        {
            Object(p, pp, "rowAddressBytes columnAddressBytes readCacheDummyBytes " + NandOpcodes + " " + NandFlags + " bufferMode");
            foreach (string field in Words(NandOpcodes)) Octet(p.GetProperty(field), At(pp, field));
            N(p, "rowAddressBytes", pp, 1, 4);
            N(p, "columnAddressBytes", pp, 1, 4);
            long cacheDummy = N(p, "readCacheDummyBytes", pp, 0, 4);
            Flags(p, NandFlags, pp);
            Setting(p.GetProperty("bufferMode"), At(pp, "bufferMode"));
            ValidateNandOpcodeSemantics(p, rid, addressBytes, dummy, method, cacheDummy, rp, pp);
        }
        _ = ValidateOpcodeRoles(bus, p, rid, rp, pp);
        return length;
    }

    // ponytail: bounded v1 command subset; add other commands only with reviewed framing tests.
    // This is not a model database or hardware qualification. Future executors also enforce runtime gates.
    private static void ValidateNorOpcodeSemantics(JsonElement parameters, JsonElement readId,
        byte[] idAddress, long idDummy, int idLength, string idMethod, string strategy,
        string readIdPath, string parametersPath)
    {
        bool standardId = readId.GetProperty("opcode").GetString() == "9F"
            && idMethod == "spi-opcode" && idAddress.Length == 0 && idDummy == 0;
        bool legacyId = readId.GetProperty("opcode").GetString() == "90"
            && idMethod == "spi-opcode-address" && idAddress.SequenceEqual(new byte[] { 0, 0, 0 })
            && idDummy == 0 && idLength == 2;
        Need(standardId || legacyId, readIdPath,
            "v1 NOR Read-ID must use JEDEC 9F or legacy 90 with address 000000 and a two-byte response");

        bool fourByte = strategy == "4-byte-opcodes";
        Is(parameters.GetProperty("readOpcode"), At(parametersPath, "readOpcode"), fourByte ? "13" : "03");
        Is(parameters.GetProperty("programOpcode"), At(parametersPath, "programOpcode"), fourByte ? "12" : "02");
        Is(parameters.GetProperty("writeEnableOpcode"), At(parametersPath, "writeEnableOpcode"), "06");
        Is(parameters.GetProperty("readStatusOpcode"), At(parametersPath, "readStatusOpcode"), "05");
    }

    private static void ValidateNorEraseOpcode(JsonElement parameters, long size,
        byte opcode, string opcodePath)
    {
        bool fourByte = parameters.GetProperty("addressStrategy").GetString() == "4-byte-opcodes";
        byte expected = size switch
        {
            4096 => fourByte ? (byte)0x21 : (byte)0x20,
            32768 => fourByte ? (byte)0x5C : (byte)0x52,
            65536 => fourByte ? (byte)0xDC : (byte)0xD8,
            _ => 0
        };
        Need(expected != 0 && opcode == expected, opcodePath,
            $"v1 NOR erase opcode must match the allowed {(fourByte ? "4-byte" : "3-byte")} command for its erase size");
    }

    private static void ValidateNandOpcodeSemantics(JsonElement parameters, JsonElement readId,
        byte[] idAddress, long idDummy, string idMethod, long cacheDummy,
        string readIdPath, string parametersPath)
    {
        bool idPrefix = (idMethod == "spi-opcode" && idAddress.Length == 0 && idDummy == 0)
            || (idMethod == "spi-opcode-address" && idAddress.SequenceEqual(new byte[] { 0 }) && idDummy == 0)
            || (idMethod == "spi-opcode-dummy" && idAddress.Length == 0 && idDummy == 1);
        Need(readId.GetProperty("opcode").GetString() == "9F" && idPrefix,
            readIdPath, "v1 NAND Read-ID must use 9F with no prefix, address 00 or one dummy byte");
        Is(parameters.GetProperty("pageReadOpcode"), At(parametersPath, "pageReadOpcode"), "13");
        string cache = parameters.GetProperty("readCacheOpcode").GetString()!;
        Need((cache == "03" && cacheDummy <= 1) || (cache == "0B" && cacheDummy == 1),
            At(parametersPath, "readCacheOpcode"), "v1 NAND cache read must be 03 with at most one dummy byte or 0B with one dummy byte");
        Is(parameters.GetProperty("programLoadOpcode"), At(parametersPath, "programLoadOpcode"), "02");
        Is(parameters.GetProperty("programExecuteOpcode"), At(parametersPath, "programExecuteOpcode"), "10");
        Is(parameters.GetProperty("writeEnableOpcode"), At(parametersPath, "writeEnableOpcode"), "06");
        Is(parameters.GetProperty("readFeatureOpcode"), At(parametersPath, "readFeatureOpcode"), "0F");
        Is(parameters.GetProperty("writeFeatureOpcode"), At(parametersPath, "writeFeatureOpcode"), "1F");
        Is(parameters.GetProperty("resetOpcode"), At(parametersPath, "resetOpcode"), "FF");
    }

    private static HashSet<byte> ValidateOpcodeRoles(string bus, JsonElement parameters,
        JsonElement readId, string readIdPath, string parametersPath)
    {
        var roles = new List<(string Path, byte Opcode)>
        {
            (At(readIdPath, "opcode"), Octet(readId.GetProperty("opcode"), At(readIdPath, "opcode")))
        };
        string[] fields = bus == "SPI_NOR"
            ? Words("readOpcode programOpcode writeEnableOpcode readStatusOpcode")
            : Words("pageReadOpcode readCacheOpcode programLoadOpcode programExecuteOpcode writeEnableOpcode readFeatureOpcode writeFeatureOpcode resetOpcode");
        foreach (string field in fields)
            roles.Add((At(parametersPath, field), Octet(parameters.GetProperty(field), At(parametersPath, field))));

        // Keep roles distinct in addition to checking the bounded opcode/transaction combinations.
        var seen = new Dictionary<byte, string>();
        foreach ((string path, byte opcode) in roles)
        {
            Need(!seen.TryGetValue(opcode, out string? previous), path,
                $"opcode {opcode:X2} conflicts with {previous}; transaction roles must remain distinct");
            seen.Add(opcode, path);
        }
        return seen.Keys.ToHashSet();
    }

    private static void CheckChip(JsonElement chip, JsonElement profiles, Dictionary<string, int> lengths, HashSet<string> keys, string path)
    {
        Object(chip, path, "key manufacturer model bus profile idMatch geometry voltageMv clockHz timeoutBasis timeoutsMs source", "nand norStatus norStatusEditor manualIdSelection statusRegisters features");
        string key = Name(Text(chip.GetProperty("key"), At(path, "key")), At(path, "key"));
        Need(keys.Add(key), At(path, "key"), $"duplicate chip key '{key}'");
        // Preserve the machine-readable path and include the stable key for user-facing diagnostics.
        try { CheckChipDetails(chip, profiles, lengths, path); }
        catch (InvalidDataException error) { throw new InvalidDataException($"{error.Message} (chip '{key}')", error); }
    }

    private static void CheckChipDetails(JsonElement chip, JsonElement profiles, Dictionary<string, int> lengths, string path)
    {
        Text(chip.GetProperty("manufacturer"), At(path, "manufacturer"));
        Text(chip.GetProperty("model"), At(path, "model"));
        string name = Name(Text(chip.GetProperty("profile"), At(path, "profile")), At(path, "profile"));
        Need(lengths.ContainsKey(name), At(path, "profile"), $"missing profile '{name}'");
        JsonElement profile = profiles.GetProperty(name), p = profile.GetProperty("parameters"), g = chip.GetProperty("geometry");
        string bus = Text(chip.GetProperty("bus"), At(path, "bus"));
        Need(bus == profile.GetProperty("bus").GetString(), At(path, "bus"), "bus does not match the referenced profile");
        if (chip.TryGetProperty("manualIdSelection", out JsonElement manualIdSelection))
        {
            Need(manualIdSelection.ValueKind == JsonValueKind.True, At(path, "manualIdSelection"),
                "manual ID selection must be true when declared");
            Need(bus == "SPI_NOR", At(path, "manualIdSelection"), "manual ID selection requires an SPI NOR record");
        }
        if (chip.TryGetProperty("norStatus", out JsonElement norStatus))
        {
            string sp = At(path, "norStatus");
            Need(bus == "SPI_NOR", sp, "NOR status layout is forbidden on another bus");
            Object(norStatus, sp, "strategy read1Opcode read2Opcode read3Opcode writePairOpcode volatileEnableOpcode bpMask cmpMask wpsMask lock2Mask suspendMask unsupported1Mask refreshWaitMs");
            foreach (var (field, value) in new (string, string)[]
            {
                ("strategy", "w25q64jv-iq-volatile-v1"), ("read1Opcode", "05"), ("read2Opcode", "35"), ("read3Opcode", "15"),
                ("writePairOpcode", "01"), ("volatileEnableOpcode", "50"), ("bpMask", "1C"), ("cmpMask", "40"),
                ("wpsMask", "04"), ("lock2Mask", "01"), ("suspendMask", "80"), ("unsupported1Mask", "80")
            }) Is(norStatus.GetProperty(field), At(sp, field), value);
            N(norStatus, "refreshWaitMs", sp, 1, 100);
            Need(chip.TryGetProperty("norStatusEditor", out JsonElement editor) &&
                editor.GetProperty("strategy").GetString() == norStatus.GetProperty("strategy").GetString(),
                sp, "protection and editor protocols must use the same strategy");
        }
        string profilePath = At("$.protocolProfiles", name);
        HashSet<byte> protocolOpcodes = bus is "I2C_EEPROM" or "SPI_EEPROM" or "MICROWIRE"
            ? new HashSet<byte>()
            : ValidateOpcodeRoles(bus, p, profile.GetProperty("readId"),
                At(profilePath, "readId"), At(profilePath, "parameters"));
        string gp = At(path, "geometry");
        Object(g, gp, "capacityBytes pageBytes eraseTypes" + (bus == "SPI_NAND" ? " pagesPerBlock blocksPerDie dieCount planesPerDie" : ""));
        long capacity = N(g, "capacityBytes", gp), page = N(g, "pageBytes", gp);
        Need(capacity % page == 0, gp, "capacity must be a multiple of page size");
        if (chip.TryGetProperty("norStatusEditor", out JsonElement statusEditor))
        {
            CheckNorStatusEditor(statusEditor, chip, path);
            Need(p.GetProperty("addressStrategy").GetString() == "3-byte" &&
                p.GetProperty("readOpcode").GetString() == "03" && p.GetProperty("programOpcode").GetString() == "02" &&
                p.GetProperty("readStatusOpcode").GetString() == "05" && p.GetProperty("busyMask").GetString() == "01" &&
                p.GetProperty("welMask").GetString() == "02", At(path, "norStatusEditor"),
                "typed status protocol requires its declared three-byte NOR command layout");
        }
        JsonElement[] erases = Items(g.GetProperty("eraseTypes"), At(gp, "eraseTypes"), bus is "I2C_EEPROM" or "SPI_EEPROM" or "MICROWIRE" ? 0 : 1);
        var sizes = new HashSet<long>();
        var opcodes = new HashSet<byte>();
        for (int i = 0; i < erases.Length; i++)
        {
            string ep = $"{gp}.eraseTypes[{i}]";
            JsonElement erase = erases[i];
            Object(erase, ep, "sizeBytes opcode timeoutMs");
            long size = N(erase, "sizeBytes", ep);
            byte opcode = Octet(erase.GetProperty("opcode"), At(ep, "opcode"));
            N(erase, "timeoutMs", ep, 1, 3600000);
            if (bus == "SPI_NOR") ValidateNorEraseOpcode(p, size, opcode, At(ep, "opcode"));
            else if (bus == "SPI_NAND")
                Need(opcode == 0xD8, At(ep, "opcode"), "v1 NAND block erase must use D8");
            Need(!protocolOpcodes.Contains(opcode), At(ep, "opcode"), "erase opcode conflicts with a profile transaction opcode");
            Need(size % page == 0 && capacity % size == 0, ep, "erase size must align to pages and divide capacity");
            Need(sizes.Add(size) && opcodes.Add(opcode), ep, "duplicate or conflicting erase size/opcode");
        }
        if (bus == "SPI_NOR")
        {
            int bytes = p.GetProperty("addressStrategy").GetString() == "3-byte" ? 3 : 4;
            Need(capacity <= 1L << (8 * bytes), gp, "NOR address strategy cannot cover capacity");
        }
        else if (bus == "SPI_NAND")
        {
            Need(chip.TryGetProperty("nand", out _), At(path, "nand"), "NAND parameters are required");
            CheckNand(chip, p, path);
        }
        else if (bus == "I2C_EEPROM")
        {
            Need(erases.Length == 0, At(gp, "eraseTypes"), "EEPROM has no erase opcode; FF fill is a write");
            long window = 1L << p.GetProperty("wordAddressBits").GetInt32();
            Need(capacity == window << p.GetProperty("bankAddressBits").GetInt32(), gp, "I2C address capacity mismatch");
            Need(page <= window && window % page == 0, At(gp, "pageBytes"), "I2C page crosses an address bank");
        }
        else
            Need(erases.Length == 0 && (bus == "SPI_EEPROM" ? capacity == 32768 && page == 64 : capacity == 128 && page == 2),
                gp, "serial EEPROM requires the exact declared geometry and no Flash erase command");
        Need(bus == "SPI_NAND" || !chip.TryGetProperty("nand", out _), At(path, "nand"), "NAND fields are forbidden on another bus");
        bool manual = bus is "I2C_EEPROM" or "SPI_EEPROM" or "MICROWIRE";
        JsonElement[] matches = Items(chip.GetProperty("idMatch"), At(path, "idMatch"), manual ? 0 : 1);
        Need(!manual || matches.Length == 0, At(path, "idMatch"), "manually selected EEPROM profiles do not expose a model ID");
        var patterns = new HashSet<(string, string)>();
        for (int i = 0; i < matches.Length; i++)
        {
            string mp = $"{path}.idMatch[{i}]";
            JsonElement match = matches[i];
            Object(match, mp, "value mask");
            byte[] value = Hex(match.GetProperty("value"), At(mp, "value"));
            byte[] mask = Hex(match.GetProperty("mask"), At(mp, "mask"));
            Need(value.Length == mask.Length && value.Length == lengths[name], mp, "ID, mask, and read-ID lengths must agree");
            Need(mask.Any(b => b != 0) && value.Select((b, j) => (b & ~mask[j]) == 0).All(b => b), mp, "empty mask or noncanonical masked value");
            Need(value.Any(b => b != 0) && !value.SequenceEqual(mask), mp, "mask would accept a floating all-00 or all-FF response");
            Need(patterns.Add((match.GetProperty("value").GetString()!, match.GetProperty("mask").GetString()!)), mp, "duplicate ID match");
        }
        JsonElement voltage = chip.GetProperty("voltageMv");
        string vp = At(path, "voltageMv");
        Object(voltage, vp, "min max selected");
        long min = N(voltage, "min", vp, 1000, 5500), max = N(voltage, "max", vp, 1000, 5500), selected = N(voltage, "selected", vp, 1000, 5500);
        Need(min <= selected && selected <= max, vp, "selected voltage is outside the operating range");
        N(chip, "clockHz", path, 1000, bus == "I2C_EEPROM" ? 1000000 : 100000000);
        Is(chip.GetProperty("timeoutBasis"), At(path, "timeoutBasis"), "host-policy");
        JsonElement times = chip.GetProperty("timeoutsMs");
        string tp = At(path, "timeoutsMs");
        Object(times, tp, bus switch { "SPI_NAND" => "transfer program pageRead reset", "I2C_EEPROM" or "SPI_EEPROM" or "MICROWIRE" => "transfer writeCycle", _ => "transfer program" });
        N(times, "transfer", tp, 1, 60000);
        if (manual) N(times, "writeCycle", tp, 1, 1000);
        else N(times, "program", tp, 1, 60000);
        if (bus == "SPI_NAND") { N(times, "pageRead", tp, 1, 10000); N(times, "reset", tp, 1, 10000); }
        CheckSources(chip, path);
    }

    private static void CheckSources(JsonElement chip, string path)
    {
        bool datasheet = false;
        JsonElement[] sources = Items(chip.GetProperty("source"), At(path, "source"), 1);
        for (int i = 0; i < sources.Length; i++)
        {
            string sp = $"{path}.source[{i}]";
            JsonElement source = sources[i];
            Object(source, sp, "kind location details");
            string kind = Choice(source.GetProperty("kind"), At(sp, "kind"), "datasheet", "source-code", "import-xml");
            datasheet |= kind == "datasheet";
            Text(source.GetProperty("location"), At(sp, "location"));
            Text(source.GetProperty("details"), At(sp, "details"));
        }
        Need(datasheet, At(path, "source"), "a suffix-specific datasheet source is required");
    }

    private static void CheckNorStatusEditor(JsonElement editor, JsonElement chip, string path)
    {
        string ep = At(path, "norStatusEditor");
        Need(chip.GetProperty("bus").GetString() == "SPI_NOR", ep, "status editor requires SPI NOR");
        Object(editor, ep, "strategy writeOpcode writeEnableOpcode volatileEnableOpcode registerCount volatileWrite manualTargetConfirmation writeTimeoutMs registers forbiddenWrites idle1Mask idle2Mask idle3Mask");
        string strategy = Choice(editor.GetProperty("strategy"), At(ep, "strategy"),
            "gd25q80c-status-v1", "w25q32bv-status-v1", "w25q64jv-iq-volatile-v1");
        bool volatileWrite = strategy == "w25q64jv-iq-volatile-v1", bp4 = strategy == "gd25q80c-status-v1";
        Is(editor.GetProperty("writeOpcode"), At(ep, "writeOpcode"), "01");
        Is(editor.GetProperty("writeEnableOpcode"), At(ep, "writeEnableOpcode"), "06");
        Is(editor.GetProperty("volatileEnableOpcode"), At(ep, "volatileEnableOpcode"), "50");
        int count = volatileWrite ? 3 : 2;
        Need(N(editor, "registerCount", ep, count, count) == count &&
            editor.GetProperty("volatileWrite").GetBoolean() == volatileWrite &&
            editor.GetProperty("manualTargetConfirmation").GetBoolean() == !volatileWrite,
            ep, "write mode and target confirmation must match the status protocol");
        N(editor, "writeTimeoutMs", ep, 1, 60000);
        Is(editor.GetProperty("idle1Mask"), ep, "03");
        Is(editor.GetProperty("idle2Mask"), ep, "80");
        Is(editor.GetProperty("idle3Mask"), ep, "00");
        JsonElement[] rules = Items(editor.GetProperty("forbiddenWrites"), At(ep, "forbiddenWrites"));
        Need(rules.Length == (volatileWrite ? 0 : 1), ep, "status-lock restrictions must match the protocol");
        foreach (JsonElement rule in rules)
        {
            Object(rule, ep, "sr1Mask sr2Mask sr3Mask");
            Is(rule.GetProperty("sr1Mask"), ep, bp4 ? "00" : "80");
            Is(rule.GetProperty("sr2Mask"), ep, "01");
            Is(rule.GetProperty("sr3Mask"), ep, "00");
        }
        JsonElement[] registers = Items(editor.GetProperty("registers"), At(ep, "registers"), count);
        Need(registers.Length == count, ep, "register count must match the status protocol");
        if (volatileWrite)
        {
            Need(chip.TryGetProperty("norStatus", out _), ep, "volatile status writes require the protection protocol");
            CheckEditorRegister(registers[0], ep, 0, "SR1", "05", "E3", "1C", "00",
                [("SRP", "SRP", "80", false, false), ("SEC", "SEC", "40", false, false), ("TB", "TB", "20", false, false),
                 ("BP", "BP[2:0]", "1C", true, false), ("WEL", "WEL", "02", false, false), ("BUSY", "BUSY", "01", false, false)]);
            CheckEditorRegister(registers[1], ep, 1, "SR2", "35", "87", "40", "38",
                [("SUS", "SUS", "80", false, false), ("CMP", "CMP", "40", true, false),
                 ("LB", "LB[3:1] (OTP)", "38", false, true), ("QE", "QE", "02", false, false), ("SRL", "SRL", "01", false, false)]);
            CheckEditorRegister(registers[2], ep, 2, "SR3", "15", "FF", "00", "00",
                [("DRV", "DRV[1:0]", "60", false, false), ("WPS", "WPS", "04", false, false)]);
        }
        else
        {
            Need(!chip.TryGetProperty("norStatus", out _), ep, "nonvolatile editor cannot use a volatile protection protocol");
            CheckEditorRegister(registers[0], ep, 0, "SR1", "05", "03", "FC", "00", bp4
                ? [("SRP0", "SRP0", "80", true, false), ("BP", "BP[4:0]", "7C", true, false),
                   ("WEL", "WEL", "02", false, false), ("BUSY", "BUSY", "01", false, false)]
                : [("SRP0", "SRP0", "80", true, false), ("SEC", "SEC", "40", true, false), ("TB", "TB", "20", true, false),
                   ("BP", "BP[2:0]", "1C", true, false), ("WEL", "WEL", "02", false, false), ("BUSY", "BUSY", "01", false, false)]);
            CheckEditorRegister(registers[1], ep, 1, "SR2", "35", bp4 ? "B8" : "84", "43", bp4 ? "04" : "38", bp4
                ? [("CMP", "CMP", "40", true, false), ("QE", "QE", "02", true, false),
                   ("SRP1", "SRP1", "01", true, false), ("LB", "LB (OTP)", "04", false, true),
                   ("HPF", "HPF", "20", false, false), ("SUS", "SUS", "80", false, false)]
                : [("SUS", "SUS", "80", false, false), ("CMP", "CMP", "40", true, false),
                   ("LB", "LB[3:1] (OTP)", "38", false, true), ("QE", "QE", "02", true, false), ("SRP1", "SRP1", "01", true, false)]);
            if (!bp4) Need(chip.TryGetProperty("manualIdSelection", out JsonElement manual) && manual.ValueKind == JsonValueKind.True,
                ep, "shared-ID protocol requires manual selection");
        }
        JsonElement id = chip.GetProperty("idMatch");
        string expectedId = volatileWrite ? "EF4017" : bp4 ? "C84014" : "EF4016";
        Need(id.GetArrayLength() == 1 && id[0].GetProperty("value").GetString() == expectedId &&
            id[0].GetProperty("mask").GetString() == "FFFFFF", At(path, "idMatch"), "ID must match the status protocol");
        JsonElement geometry = chip.GetProperty("geometry");
        Need(geometry.GetProperty("capacityBytes").GetInt64() == (volatileWrite ? 8L << 20 : bp4 ? 1L << 20 : 4L << 20) &&
            geometry.GetProperty("pageBytes").GetInt64() == 256, ep, "geometry must match the status protocol");
    }

    private static void CheckEditorRegister(JsonElement register, string path, int index, string name, string opcode,
        string readOnly, string editable, string oneTime,
        (string Key, string Name, string Mask, bool Editable, bool OneTime)[] expectedFields)
    {
        Object(register, path, "index name readOpcode readOnlyMask editableMask oneTimeMask fields");
        Need(N(register, "index", path, index, index) == index, At(path, "index"), "register order is fixed");
        Is(register.GetProperty("name"), At(path, "name"), name);
        Is(register.GetProperty("readOpcode"), At(path, "readOpcode"), opcode);
        Is(register.GetProperty("readOnlyMask"), At(path, "readOnlyMask"), readOnly);
        Is(register.GetProperty("editableMask"), At(path, "editableMask"), editable);
        Is(register.GetProperty("oneTimeMask"), At(path, "oneTimeMask"), oneTime);
        JsonElement[] fields = Items(register.GetProperty("fields"), At(path, "fields"), expectedFields.Length);
        Need(fields.Length == expectedFields.Length, At(path, "fields"), "field list does not match the reviewed status layout");
        for (int i = 0; i < fields.Length; i++)
        {
            string fp = $"{path}.fields[{i}]";
            Object(fields[i], fp, "key name registerIndex mask editable", "oneTime");
            var expected = expectedFields[i];
            Is(fields[i].GetProperty("key"), At(fp, "key"), expected.Key);
            Is(fields[i].GetProperty("name"), At(fp, "name"), expected.Name);
            Need(N(fields[i], "registerIndex", fp, index, index) == index, At(fp, "registerIndex"), "field register index mismatch");
            Is(fields[i].GetProperty("mask"), At(fp, "mask"), expected.Mask);
            Need(fields[i].GetProperty("editable").GetBoolean() == expected.Editable, At(fp, "editable"), "field editability mismatch");
            if (expected.OneTime) Need(fields[i].TryGetProperty("oneTime", out JsonElement otp) && otp.GetBoolean(), At(fp, "oneTime"), "OTP field must be explicit");
            else Need(!fields[i].TryGetProperty("oneTime", out _), At(fp, "oneTime"), "unexpected one-time field");
        }
    }

    private static void CheckNand(JsonElement chip, JsonElement p, string path)
    {
        JsonElement g = chip.GetProperty("geometry"), n = chip.GetProperty("nand");
        string gp = At(path, "geometry"), np = At(path, "nand");
        Object(n, np, "planeSelect dieSelect programOrder partialProgramPolicy ecc oob badBlocks", "programming");
        if (n.TryGetProperty("programming", out JsonElement programming))
        {
            string wp = At(np, "programming");
            Object(programming, wp, "strategy protectionRegister unprotectedValue writeDisableOpcode lutEntryBytes lutEncoding lutUnusedEntry");
            Is(programming.GetProperty("strategy"), At(wp, "strategy"), "w25n01gv-main-v1");
            Is(programming.GetProperty("protectionRegister"), At(wp, "protectionRegister"), "A0");
            Is(programming.GetProperty("unprotectedValue"), At(wp, "unprotectedValue"), "00");
            Is(programming.GetProperty("writeDisableOpcode"), At(wp, "writeDisableOpcode"), "04");
            Need(N(programming, "lutEntryBytes", wp, 4, 4) == 4, wp, "unsupported LUT entry width");
            Is(programming.GetProperty("lutEncoding"), At(wp, "lutEncoding"), "be16-lba15-enable-lba14-invalid-be16-pba");
            Is(programming.GetProperty("lutUnusedEntry"), At(wp, "lutUnusedEntry"), "00000000");
        }
        long page = g.GetProperty("pageBytes").GetInt64(), capacity = g.GetProperty("capacityBytes").GetInt64();
        long pagesPerBlock = N(g, "pagesPerBlock", gp), blocksPerDie = N(g, "blocksPerDie", gp), dies = N(g, "dieCount", gp), planes = N(g, "planesPerDie", gp);
        long block = Multiply(page, pagesPerBlock, gp);
        Need(capacity == Multiply(Multiply(block, blocksPerDie, gp), dies, gp), gp, "NAND capacity/geometry mismatch");
        JsonElement erases = g.GetProperty("eraseTypes");
        Need(erases.GetArrayLength() == 1 && erases[0].GetProperty("sizeBytes").GetInt64() == block, At(gp, "eraseTypes"), "NAND requires exactly one page-aligned erase block");
        Need(dies == 1 && planes == 1, gp, "multiple dies or planes require a new supported strategy");
        Is(n.GetProperty("planeSelect"), At(np, "planeSelect"), "none");
        Is(n.GetProperty("dieSelect"), At(np, "dieSelect"), "none");
        Is(n.GetProperty("programOrder"), At(np, "programOrder"), "ascending-pages");
        Is(n.GetProperty("partialProgramPolicy"), At(np, "partialProgramPolicy"), "full-page-once");
        JsonElement ecc = n.GetProperty("ecc"), oob = n.GetProperty("oob"), bad = n.GetProperty("badBlocks");
        string ep = At(np, "ecc"), op = At(np, "oob"), bp = At(np, "badBlocks");
        Object(ecc, ep, "mode stepDataBytes strengthBits enable statusRegister statusMask cleanValues correctedValues uncorrectableValues");
        Is(ecc.GetProperty("mode"), At(ep, "mode"), "on-die");
        long step = N(ecc, "stepDataBytes", ep);
        N(ecc, "strengthBits", ep, 1, 64);
        Need(page % step == 0, At(ep, "stepDataBytes"), "ECC step must divide the main-data page");
        JsonElement enable = ecc.GetProperty("enable"), buffer = p.GetProperty("bufferMode");
        byte enableMask = Setting(enable, At(ep, "enable"));
        Need(enable.GetProperty("register").GetString() != buffer.GetProperty("register").GetString()
             || (enableMask & Octet(buffer.GetProperty("mask"), At(ep, "enable"))) == 0, At(ep, "enable"), "ECC and buffer control fields overlap");
        Octet(ecc.GetProperty("statusRegister"), At(ep, "statusRegister"));
        byte mask = Octet(ecc.GetProperty("statusMask"), At(ep, "statusMask"));
        Need(mask != 0, At(ep, "statusMask"), "ECC status mask cannot be empty");
        if (ecc.GetProperty("statusRegister").GetString() == p.GetProperty("statusRegister").GetString())
            Need((mask & Flags(p, NandFlags, ep)) == 0, At(ep, "statusMask"), "ECC mask overlaps status flags");
        var codes = new HashSet<byte>();
        foreach (string category in Words("cleanValues correctedValues uncorrectableValues"))
        {
            JsonElement[] values = Items(ecc.GetProperty(category), At(ep, category), 1);
            for (int i = 0; i < values.Length; i++)
            {
                string cp = $"{ep}.{category}[{i}]";
                byte code = Octet(values[i], cp);
                Need((code & ~mask) == 0 && codes.Add(code), cp, "invalid, duplicate, or overlapping ECC status code");
            }
        }
        for (int i = 0; i <= 255; i++)
            Need((i & ~mask) != 0 || codes.Contains((byte)i), ep, "ECC status map is incomplete; unknown states must fail closed");
        Object(oob, op, "sizeBytes hostWritePolicy reservedRegions freeRegions eccRegions");
        long oobSize = N(oob, "sizeBytes", op);
        Is(oob.GetProperty("hostWritePolicy"), At(op, "hostWritePolicy"), "forbidden");
        var regions = new List<(long Start, long End)>();
        var reserved = new List<(long Start, long End)>();
        foreach (string category in Words("reservedRegions freeRegions eccRegions"))
        {
            JsonElement[] values = Items(oob.GetProperty(category), At(op, category), 1);
            for (int i = 0; i < values.Length; i++)
            {
                string rp = $"{op}.{category}[{i}]";
                Object(values[i], rp, "offset length");
                long start = N(values[i], "offset", rp, 0), end = checked(start + N(values[i], "length", rp));
                Need(end <= oobSize, rp, "OOB region is out of bounds");
                regions.Add((start, end));
                if (category == "reservedRegions") reserved.Add((start, end));
            }
        }
        long cursor = 0;
        foreach (var region in regions.OrderBy(r => r.Start))
        {
            Need(region.Start == cursor, op, "OOB regions overlap or leave undocumented gaps");
            cursor = region.End;
        }
        Need(cursor == oobSize, op, "OOB regions must cover the entire spare area");
        Need(capacity / page <= 1L << (8 * p.GetProperty("rowAddressBytes").GetInt32()), gp, "row address cannot cover capacity");
        Need(checked(page + oobSize) <= 1L << (8 * p.GetProperty("columnAddressBytes").GetInt32()), op, "column address cannot cover main data plus OOB");
        Object(bad, bp, "scanPages markers erasedByte writePolicy lut");
        var scanned = new HashSet<long>();
        JsonElement[] scans = Items(bad.GetProperty("scanPages"), At(bp, "scanPages"), 1);
        for (int i = 0; i < scans.Length; i++)
        {
            string sp = $"{bp}.scanPages[{i}]";
            Need(scanned.Add(Number(scans[i], sp, 0, pagesPerBlock - 1)), sp, "duplicate scan page");
        }
        var markers = new HashSet<(string Area, long Start, long Length)>();
        JsonElement[] markerValues = Items(bad.GetProperty("markers"), At(bp, "markers"), 1);
        for (int i = 0; i < markerValues.Length; i++)
        {
            string mp = $"{bp}.markers[{i}]";
            JsonElement marker = markerValues[i];
            Object(marker, mp, "area offset length");
            string area = Choice(marker.GetProperty("area"), At(mp, "area"), "main", "oob");
            long start = N(marker, "offset", mp, 0), length = N(marker, "length", mp), end = checked(start + length);
            Need(end <= (area == "main" ? page : oobSize), mp, "bad-block marker is out of bounds");
            Need(area != "oob" || reserved.Any(r => r.Start <= start && end <= r.End), mp, "OOB bad-block marker must lie entirely in one reserved region");
            Need(markers.Add((area, start, length)), mp, "duplicate bad-block marker");
        }
        if (n.TryGetProperty("programming", out _))
            Need(markers.SetEquals(new[] { ("main", 0L, 1L), ("oob", 0L, 2L) }), At(bp, "markers"),
                "the W25N01GV marker layout is main[0] and OOB[0..1]");
        Is(bad.GetProperty("erasedByte"), At(bp, "erasedByte"), "FF");
        Is(bad.GetProperty("writePolicy"), At(bp, "writePolicy"), "abort-on-bad-block");
        JsonElement lut = bad.GetProperty("lut");
        string lp = At(bp, "lut");
        Object(lut, lp, "readOpcode dummyBytes entries policy");
        Is(lut.GetProperty("readOpcode"), At(lp, "readOpcode"), "A5");
        N(lut, "dummyBytes", lp, 0, 4);
        N(lut, "entries", lp, 1, 1024);
        Is(lut.GetProperty("policy"), At(lp, "policy"), "refuse-nonempty");
    }

    private static void RejectDuplicateProperties(JsonElement value, string path)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                string child = At(path, property.Name);
                Need(names.Add(property.Name), child, "duplicate JSON object property");
                RejectDuplicateProperties(property.Value, child);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement child in value.EnumerateArray()) RejectDuplicateProperties(child, $"{path}[{index++}]");
        }
    }

    private static void Object(JsonElement value, string path, string required, string optional = "")
    {
        Need(value.ValueKind == JsonValueKind.Object, path, "expected object");
        var allowed = new HashSet<string>(Words(required + " " + optional), StringComparer.Ordinal);
        foreach (string field in Words(required)) Need(value.TryGetProperty(field, out _), At(path, field), "required field is missing");
        foreach (JsonProperty property in value.EnumerateObject()) Need(allowed.Contains(property.Name), At(path, property.Name), "unknown field");
    }

    private static JsonElement[] Items(JsonElement value, string path, int minimum = 0)
    {
        Need(value.ValueKind == JsonValueKind.Array, path, "expected array");
        Need(value.GetArrayLength() >= minimum, path, $"at least {minimum} array entries required");
        return value.EnumerateArray().ToArray();
    }

    private static long N(JsonElement value, string name, string path, long low = 1, long high = MaxInteger) => Number(value.GetProperty(name), At(path, name), low, high);

    private static long Number(JsonElement value, string path, long low = 1, long high = MaxInteger)
    {
        Need(value.ValueKind == JsonValueKind.Number, path, $"expected integer {low}..{high}");
        string raw = value.GetRawText();
        Need(!raw.Contains('.') && !raw.Contains('e') && !raw.Contains('E') && value.TryGetInt64(out long _), path, $"expected integer {low}..{high}");
        long number = value.GetInt64();
        Need(number >= low && number <= high, path, $"expected integer {low}..{high}");
        return number;
    }

    private static string Text(JsonElement value, string path)
    {
        Need(value.ValueKind == JsonValueKind.String, path, "expected nonempty text");
        string text = value.GetString()!;
        Need(!string.IsNullOrWhiteSpace(text), path, "nonempty text required");
        return text;
    }

    private static string Name(string value, string path)
    {
        Need(Regex.IsMatch(value, @"\A[a-z][a-z0-9-]{0,79}\z", RegexOptions.CultureInvariant), path, "expected a lowercase stable name of 1..80 characters");
        return value;
    }

    private static byte[] Hex(JsonElement value, string path, int minimum = 1, int maximum = 16)
    {
        Need(value.ValueKind == JsonValueKind.String, path, "expected uppercase hexadecimal text");
        string text = value.GetString()!;
        Need(text.Length % 2 == 0 && text.Length >= minimum * 2 && text.Length <= maximum * 2
             && text.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'), path, $"expected {minimum}..{maximum} bytes of uppercase hexadecimal without a prefix");
        return Convert.FromHexString(text);
    }

    private static byte Octet(JsonElement value, string path) => Hex(value, path, 1, 1)[0];

    private static byte Setting(JsonElement value, string path)
    {
        Object(value, path, "register mask value");
        Octet(value.GetProperty("register"), At(path, "register"));
        byte mask = Octet(value.GetProperty("mask"), At(path, "mask"));
        byte selected = Octet(value.GetProperty("value"), At(path, "value"));
        Need(mask != 0 && selected == mask, path, "enable value must set every mask bit and no other bits");
        return mask;
    }

    private static int Flags(JsonElement value, string fields, string path)
    {
        int used = 0;
        foreach (string field in Words(fields))
        {
            string fp = At(path, field);
            byte mask = Octet(value.GetProperty(field), fp);
            Need(mask != 0 && (mask & (mask - 1)) == 0 && (used & mask) == 0, fp, "status flags must be nonzero, one-bit, and disjoint");
            used |= mask;
        }
        return used;
    }

    private static string Choice(JsonElement value, string path, params string[] allowed)
    {
        string text = Text(value, path);
        Need(allowed.Contains(text, StringComparer.Ordinal), path, $"expected one of: {string.Join(", ", allowed)}");
        return text;
    }

    private static void Is(JsonElement value, string path, string expected) => Need(value.ValueKind == JsonValueKind.String && value.GetString() == expected, path, $"expected '{expected}'");
    private static string[] Words(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    private static string At(string path, string name) => Regex.IsMatch(name, @"\A[A-Za-z_$][A-Za-z0-9_$]*\z", RegexOptions.CultureInvariant) ? path + "." + name : path + "[" + JsonSerializer.Serialize(name) + "]";
    private static void Need(bool condition, string path, string reason) { if (!condition) throw new InvalidDataException($"{path}: {reason}"); }
    private static long Multiply(long a, long b, string path)
    {
        try { return checked(a * b); }
        catch (OverflowException error) { throw new InvalidDataException($"{path}: geometry multiplication overflow", error); }
    }
}
