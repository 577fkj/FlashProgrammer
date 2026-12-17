using System.Security.Cryptography;
using System.Text.Json;

namespace FlashProgrammer.Chips;

public sealed record NorEraseType(long SizeBytes, byte Opcode, int TimeoutMs);

public sealed record NorStatusProtocol(string Strategy, byte Read1Opcode, byte Read2Opcode, byte Read3Opcode,
    byte WritePairOpcode, byte VolatileEnableOpcode, byte BpMask, byte CmpMask, byte WpsMask,
    byte Lock2Mask, byte SuspendMask, byte Unsupported1Mask, int RefreshWaitMs);

public sealed record NorStatusFieldDescriptor(string Key, string Name, int RegisterIndex, byte Mask,
    bool Editable, bool OneTimeProgrammable = false);
public sealed record NorStatusRegisterDescriptor(int Index, string Name, byte ReadOpcode,
    byte ReadOnlyMask, byte EditableMask, byte OneTimeMask, IReadOnlyList<NorStatusFieldDescriptor> Fields);
public sealed record NorStatusWriteRestriction(byte Sr1Mask, byte Sr2Mask, byte Sr3Mask);
public sealed record NorStatusEditorProtocol(string Strategy, byte WriteOpcode, byte WriteEnableOpcode,
    byte VolatileEnableOpcode, int RegisterCount, bool VolatileWrite, bool ManualTargetConfirmation,
    int WriteTimeoutMs, IReadOnlyList<NorStatusRegisterDescriptor> Registers,
    IReadOnlyList<NorStatusWriteRestriction> ForbiddenWrites, byte Idle1Mask, byte Idle2Mask, byte Idle3Mask);

public sealed record NorChipProtocol(string AddressStrategy, byte ReadOpcode, byte ProgramOpcode,
    byte WriteEnableOpcode, byte ReadStatusOpcode, byte BusyMask, byte WelMask, int ProgramTimeoutMs,
    IReadOnlyList<NorEraseType> EraseTypes);

public sealed record I2cEepromChipProtocol(byte BaseAddress7Bit, int WordAddressBytes, int WordAddressBits,
    int BankAddressBits, int PinAddressBits, string WriteCompletion, int WriteCycleTimeoutMs, bool BankBitsLow = false,
    int ControlByteAddressBits = 0, string? PageSelectStrategy = null);

public sealed record SpiEepromChipProtocol(int AddressBytes, byte ReadOpcode, byte WriteOpcode, byte ReadStatusOpcode,
    byte WriteEnableOpcode, byte WriteDisableOpcode, byte BusyMask, byte WelMask, byte ProtectionMask,
    byte WriteStatusOpcode, byte WriteProtectEnableMask, int WriteTimeoutMs);
public sealed record MicrowireChipProtocol(int AddressBits, int WordBits, int DummyReadBits, int HalfCycleUs, int WriteTimeoutMs);

public sealed record NandFeatureSetting(byte Register, byte Mask, byte Value);

public sealed record SpiNandProgrammingProtocol(string Strategy, byte ProtectionRegister, byte ProtectionValue,
    byte WriteDisableOpcode, byte ProgramLoadOpcode, byte ProgramExecuteOpcode, byte WriteEnableOpcode,
    byte WelMask, byte ProgramFailMask, byte EraseFailMask, byte EraseOpcode, int ProgramTimeoutMs,
    int EraseTimeoutMs, int PagesPerBlock, int BlockCount, int OobBytes, int EccStepBytes, int EccStrengthBits, int LutEntries, int LutDummyBytes,
    byte LutReadOpcode, int LutEntryBytes, string LutEncoding, string LutUnusedEntry,
    IReadOnlyList<long> ScanPages, IReadOnlyList<NandMarkerRegion> Markers);

public sealed record NandMarkerRegion(string Area, long Offset, long Length);

public sealed record SpiNandReadProtocol(byte ReadIdOpcode, int ReadIdDummyBytes, int ReadIdLength,
    int RowAddressBytes, int ColumnAddressBytes, int ReadCacheDummyBytes, byte PageReadOpcode,
    byte ReadCacheOpcode, byte ReadFeatureOpcode, byte StatusRegister, byte BusyMask,
    NandFeatureSetting BufferMode, NandFeatureSetting EccEnable, byte EccStatusRegister,
    byte EccStatusMask, IReadOnlyList<byte> EccCleanValues, IReadOnlyList<byte> EccCorrectedValues,
    IReadOnlyList<byte> EccUncorrectableValues, int PageReadTimeoutMs);

/// <summary>A validated, frozen snapshot of exactly one external v1 catalog.</summary>
public sealed class ChipCatalog
{
    private readonly Dictionary<string, int> readIdLengths;

    private ChipCatalog(string filePath, string sha256, JsonElement root, Dictionary<string, int> lengths)
    {
        FilePath = filePath;
        Sha256 = sha256;
        readIdLengths = lengths;
        JsonElement profiles = root.GetProperty("protocolProfiles");
        SelectableChips = Array.AsReadOnly(root.GetProperty("chips").EnumerateArray().Select(chip =>
        {
            if (!chip.TryGetProperty("profile", out JsonElement profileName)) return new ChipEntry(chip);
            JsonElement profile = profiles.GetProperty(profileName.GetString()!);
            JsonElement readId = profile.GetProperty("readId"), parameters = profile.GetProperty("parameters");
            string? opcode = readId.TryGetProperty("opcode", out JsonElement value) ? value.GetString() : null;
            string? readOpcode = parameters.TryGetProperty("readOpcode", out JsonElement read) ? read.GetString() : null;
            string? addressStrategy = parameters.TryGetProperty("addressStrategy", out JsonElement strategy) ? strategy.GetString() : null;
            return new ChipEntry(chip, profile, opcode, lengths[chip.GetProperty("profile").GetString()!], readOpcode, addressStrategy);
        }).ToArray());
        Chips = SelectableChips.All(chip => !chip.IsImported) ? SelectableChips
            : Array.AsReadOnly(SelectableChips.Where(chip => !chip.IsImported).ToArray());
    }

    public string FilePath { get; }
    public string Sha256 { get; }
    public IReadOnlyList<ChipEntry> Chips { get; }
    public IReadOnlyList<ChipEntry> SelectableChips { get; }
    public int ProfileCount => readIdLengths.Count;

    /// <summary>Strict JSON and v1 validation; never falls back to a bundled or previous catalog.</summary>
    /// <exception cref="JsonException">Invalid JSON, including non-finite numbers, comments, and trailing commas.</exception>
    /// <exception cref="InvalidDataException">A v1 constraint failed; the message identifies the JSON path.</exception>
    public static ChipCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        byte[] bytes = File.ReadAllBytes(fullPath);
        using JsonDocument document = JsonDocument.Parse(bytes);
        Dictionary<string, int> lengths = CatalogValidator.Validate(document.RootElement);
        return new ChipCatalog(fullPath, Convert.ToHexString(SHA256.HashData(bytes)), document.RootElement, lengths);
    }

    /// <summary>
    /// Returns every entry matching this exact profile transaction and response length.
    /// Callers must collect candidates across their probe transactions; neither an ID nor manual selection authorizes writes.
    /// Manual-only I2C profiles never match a response.
    /// </summary>
    public IReadOnlyList<ChipEntry> Match(string profileName, byte[] response)
    {
        ArgumentNullException.ThrowIfNull(profileName);
        ArgumentNullException.ThrowIfNull(response);
        if (!readIdLengths.TryGetValue(profileName, out int length))
            throw new ArgumentException($"Unknown profile '{profileName}'.", nameof(profileName));
        if (length == 0 || response.Length != length || response.All(b => b == 0) || response.All(b => b == 255))
            return Array.Empty<ChipEntry>();
        return Array.AsReadOnly(Chips.Where(c => c.ProfileName == profileName && !c.ManualIdSelection && c.Matches(response)).ToArray());
    }

    public IReadOnlyList<ChipEntry> MatchNorJedecId(byte[] response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Length != 3 || response.All(b => b == 0) || response.All(b => b == 255))
            return Array.Empty<ChipEntry>();
        return Array.AsReadOnly(Chips.Where(chip => chip.Bus == "SPI_NOR" &&
            !chip.ManualStatusTarget && !chip.ManualIdSelection &&
            chip.ReadIdOpcode == "9F" && chip.ReadIdLength == 3 && chip.Matches(response)).ToArray());
    }
}

/// <summary>Immutable validated metadata and read profile. A configuration declaration is not hardware write authorization.</summary>
public sealed partial class ChipEntry
{
    private readonly (byte[] Value, byte[] Mask)[] matches;

    internal ChipEntry(JsonElement chip, JsonElement profile, string? readIdOpcode, int readIdLength,
        string? readOpcode, string? addressStrategy)
    {
        Key = chip.GetProperty("key").GetString()!;
        Manufacturer = chip.GetProperty("manufacturer").GetString()!;
        Model = chip.GetProperty("model").GetString()!;
        StatusRegisters = ChipStatusDefinition.Parse(chip);
        ParseFeatures(chip);
        Bus = chip.GetProperty("bus").GetString()!;
        ProfileName = chip.GetProperty("profile").GetString()!;
        ReadIdOpcode = readIdOpcode;
        ReadIdLength = readIdLength;
        ReadOpcode = readOpcode;
        AddressStrategy = addressStrategy;
        JsonElement geometry = chip.GetProperty("geometry"), voltage = chip.GetProperty("voltageMv");
        CapacityBytes = geometry.GetProperty("capacityBytes").GetInt64();
        PageBytes = geometry.GetProperty("pageBytes").GetInt64();
        VoltageMinMv = voltage.GetProperty("min").GetInt32();
        VoltageMaxMv = voltage.GetProperty("max").GetInt32();
        VoltageSelectedMv = voltage.GetProperty("selected").GetInt32();
        ClockHz = chip.GetProperty("clockHz").GetInt32();
        ManualIdSelection = chip.TryGetProperty("manualIdSelection", out JsonElement manualSelection) && manualSelection.GetBoolean();
        if (Bus == "SPI_NOR")
        {
            JsonElement parameters = profile.GetProperty("parameters");
            JsonElement times = chip.GetProperty("timeoutsMs");
            EraseTypes = Array.AsReadOnly(geometry.GetProperty("eraseTypes").EnumerateArray().Select(erase =>
                new NorEraseType(erase.GetProperty("sizeBytes").GetInt64(),
                    Convert.ToByte(erase.GetProperty("opcode").GetString(), 16),
                    erase.GetProperty("timeoutMs").GetInt32())).ToArray());
            NorProtocol = new NorChipProtocol(
                parameters.GetProperty("addressStrategy").GetString()!,
                Convert.ToByte(parameters.GetProperty("readOpcode").GetString(), 16),
                Convert.ToByte(parameters.GetProperty("programOpcode").GetString(), 16),
                Convert.ToByte(parameters.GetProperty("writeEnableOpcode").GetString(), 16),
                Convert.ToByte(parameters.GetProperty("readStatusOpcode").GetString(), 16),
                Convert.ToByte(parameters.GetProperty("busyMask").GetString(), 16),
                Convert.ToByte(parameters.GetProperty("welMask").GetString(), 16),
                times.GetProperty("program").GetInt32(), EraseTypes);
            if (chip.TryGetProperty("norStatus", out JsonElement status))
                NorStatusProtocol = new NorStatusProtocol(status.GetProperty("strategy").GetString()!,
                    Convert.ToByte(status.GetProperty("read1Opcode").GetString(), 16),
                    Convert.ToByte(status.GetProperty("read2Opcode").GetString(), 16),
                    Convert.ToByte(status.GetProperty("read3Opcode").GetString(), 16),
                    Convert.ToByte(status.GetProperty("writePairOpcode").GetString(), 16),
                    Convert.ToByte(status.GetProperty("volatileEnableOpcode").GetString(), 16),
                    Convert.ToByte(status.GetProperty("bpMask").GetString(), 16),
                    Convert.ToByte(status.GetProperty("cmpMask").GetString(), 16),
                    Convert.ToByte(status.GetProperty("wpsMask").GetString(), 16),
                    Convert.ToByte(status.GetProperty("lock2Mask").GetString(), 16),
                    Convert.ToByte(status.GetProperty("suspendMask").GetString(), 16),
                    Convert.ToByte(status.GetProperty("unsupported1Mask").GetString(), 16),
                    status.GetProperty("refreshWaitMs").GetInt32());
            if (chip.TryGetProperty("norStatusEditor", out JsonElement editor))
                NorStatusEditorProtocol = ParseStatusEditor(editor);
        }
        else if (Bus == "I2C_EEPROM")
        {
            JsonElement parameters = profile.GetProperty("parameters");
            I2cEepromProtocol = new I2cEepromChipProtocol(
                checked((byte)parameters.GetProperty("baseAddress7Bit").GetInt32()),
                parameters.GetProperty("wordAddressBytes").GetInt32(),
                parameters.GetProperty("wordAddressBits").GetInt32(),
                parameters.GetProperty("bankAddressBits").GetInt32(),
                parameters.GetProperty("pinAddressBits").GetInt32(),
                parameters.GetProperty("writeCompletion").GetString()!,
                chip.GetProperty("timeoutsMs").GetProperty("writeCycle").GetInt32());
        }
        else if (Bus == "SPI_EEPROM")
        {
            JsonElement p = profile.GetProperty("parameters");
            SpiEepromProtocol = new(p.GetProperty("addressBytes").GetInt32(),
                Convert.ToByte(p.GetProperty("readOpcode").GetString(), 16), Convert.ToByte(p.GetProperty("writeOpcode").GetString(), 16),
                Convert.ToByte(p.GetProperty("readStatusOpcode").GetString(), 16), Convert.ToByte(p.GetProperty("writeEnableOpcode").GetString(), 16),
                Convert.ToByte(p.GetProperty("writeDisableOpcode").GetString(), 16), Convert.ToByte(p.GetProperty("busyMask").GetString(), 16),
                Convert.ToByte(p.GetProperty("welMask").GetString(), 16), Convert.ToByte(p.GetProperty("protectionMask").GetString(), 16),
                Convert.ToByte(p.GetProperty("writeStatusOpcode").GetString(), 16), Convert.ToByte(p.GetProperty("writeProtectEnableMask").GetString(), 16),
                chip.GetProperty("timeoutsMs").GetProperty("writeCycle").GetInt32());
        }
        else if (Bus == "MICROWIRE")
        {
            JsonElement p = profile.GetProperty("parameters");
            MicrowireProtocol = new(p.GetProperty("addressBits").GetInt32(), p.GetProperty("wordBits").GetInt32(),
                p.GetProperty("dummyReadBits").GetInt32(), p.GetProperty("halfCycleUs").GetInt32(),
                chip.GetProperty("timeoutsMs").GetProperty("writeCycle").GetInt32());
        }
        else if (Bus == "SPI_NAND")
        {
            JsonElement parameters = profile.GetProperty("parameters");
            JsonElement readId = profile.GetProperty("readId");
            JsonElement nand = chip.GetProperty("nand");
            JsonElement ecc = nand.GetProperty("ecc");
            SpiNandReadProtocol = new SpiNandReadProtocol(
                Convert.ToByte(readId.GetProperty("opcode").GetString(), 16),
                readId.GetProperty("dummyBytes").GetInt32(), readId.GetProperty("lengthBytes").GetInt32(),
                parameters.GetProperty("rowAddressBytes").GetInt32(),
                parameters.GetProperty("columnAddressBytes").GetInt32(),
                parameters.GetProperty("readCacheDummyBytes").GetInt32(),
                Convert.ToByte(parameters.GetProperty("pageReadOpcode").GetString(), 16),
                Convert.ToByte(parameters.GetProperty("readCacheOpcode").GetString(), 16),
                Convert.ToByte(parameters.GetProperty("readFeatureOpcode").GetString(), 16),
                Convert.ToByte(parameters.GetProperty("statusRegister").GetString(), 16),
                Convert.ToByte(parameters.GetProperty("busyMask").GetString(), 16),
                FeatureSetting(parameters.GetProperty("bufferMode")), FeatureSetting(ecc.GetProperty("enable")),
                Convert.ToByte(ecc.GetProperty("statusRegister").GetString(), 16),
                Convert.ToByte(ecc.GetProperty("statusMask").GetString(), 16),
                ReadByteValues(ecc.GetProperty("cleanValues")),
                ReadByteValues(ecc.GetProperty("correctedValues")),
                ReadByteValues(ecc.GetProperty("uncorrectableValues")),
                chip.GetProperty("timeoutsMs").GetProperty("pageRead").GetInt32());
            if (nand.TryGetProperty("programming", out JsonElement programming))
            {
                JsonElement lut = nand.GetProperty("badBlocks").GetProperty("lut");
                JsonElement erase = geometry.GetProperty("eraseTypes")[0];
                SpiNandProgrammingProtocol = new SpiNandProgrammingProtocol(
                    programming.GetProperty("strategy").GetString()!,
                    Convert.ToByte(programming.GetProperty("protectionRegister").GetString(), 16),
                    Convert.ToByte(programming.GetProperty("unprotectedValue").GetString(), 16),
                    Convert.ToByte(programming.GetProperty("writeDisableOpcode").GetString(), 16),
                    Convert.ToByte(parameters.GetProperty("programLoadOpcode").GetString(), 16),
                    Convert.ToByte(parameters.GetProperty("programExecuteOpcode").GetString(), 16),
                    Convert.ToByte(parameters.GetProperty("writeEnableOpcode").GetString(), 16),
                    Convert.ToByte(parameters.GetProperty("welMask").GetString(), 16),
                    Convert.ToByte(parameters.GetProperty("programFailMask").GetString(), 16),
                    Convert.ToByte(parameters.GetProperty("eraseFailMask").GetString(), 16),
                    Convert.ToByte(erase.GetProperty("opcode").GetString(), 16),
                    chip.GetProperty("timeoutsMs").GetProperty("program").GetInt32(),
                    erase.GetProperty("timeoutMs").GetInt32(), geometry.GetProperty("pagesPerBlock").GetInt32(),
                    geometry.GetProperty("blocksPerDie").GetInt32(), nand.GetProperty("oob").GetProperty("sizeBytes").GetInt32(),
                    ecc.GetProperty("stepDataBytes").GetInt32(), ecc.GetProperty("strengthBits").GetInt32(),
                    lut.GetProperty("entries").GetInt32(), lut.GetProperty("dummyBytes").GetInt32(),
                    Convert.ToByte(lut.GetProperty("readOpcode").GetString(), 16),
                    programming.GetProperty("lutEntryBytes").GetInt32(), programming.GetProperty("lutEncoding").GetString()!,
                    programming.GetProperty("lutUnusedEntry").GetString()!,
                    Array.AsReadOnly(nand.GetProperty("badBlocks").GetProperty("scanPages").EnumerateArray().Select(v => v.GetInt64()).ToArray()),
                    Array.AsReadOnly(nand.GetProperty("badBlocks").GetProperty("markers").EnumerateArray().Select(v =>
                        new NandMarkerRegion(v.GetProperty("area").GetString()!, v.GetProperty("offset").GetInt64(), v.GetProperty("length").GetInt64())).ToArray()));
            }
        }
        matches = chip.GetProperty("idMatch").EnumerateArray().Select(m => (
            Convert.FromHexString(m.GetProperty("value").GetString()!),
            Convert.FromHexString(m.GetProperty("mask").GetString()!))).ToArray();
    }

    public string IdText => string.Join(" / ", matches.Select(match => Convert.ToHexString(match.Value)));

    public string Key { get; }
    public string Manufacturer { get; }
    public string Model { get; }
    public string Bus { get; }
    public string ProfileName { get; }
    public string? ReadIdOpcode { get; }
    public int ReadIdLength { get; }
    public string? ReadOpcode { get; }
    public string? AddressStrategy { get; }
    public long CapacityBytes { get; }
    public long PageBytes { get; }
    public int VoltageMinMv { get; }
    public int VoltageMaxMv { get; }
    public int VoltageSelectedMv { get; }
    public decimal VoltageSelectedV => VoltageSelectedMv / 1000m;
    public string TypeName => Bus switch
    {
        "MICROWIRE" => "Microwire", "SPI_DATAFLASH" => "SPI DataFlash", "SPI_STACK" => "SPI Stack",
        "LPC_FWH" => "LPC / FWH", _ => Bus.Replace('_', ' ')
    };
    public bool IsImported { get; }
    public string CapacityText => CapacityBytes > 0 ? CapacityBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
    public string PageText => PageBytes > 0 ? PageBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
    public string VoltageText => VoltageSelectedMv > 0 ? VoltageSelectedV.ToString("0.###", System.Globalization.CultureInfo.CurrentCulture) : "";
    public int ClockHz { get; }
    public NorChipProtocol? NorProtocol { get; }
    public NorStatusProtocol? NorStatusProtocol { get; }
    public NorStatusEditorProtocol? NorStatusEditorProtocol { get; }
    public bool ManualStatusTarget => NorStatusEditorProtocol?.ManualTargetConfirmation == true;
    public bool ManualIdSelection { get; }
    public I2cEepromChipProtocol? I2cEepromProtocol { get; }
    public SpiEepromChipProtocol? SpiEepromProtocol { get; }
    public MicrowireChipProtocol? MicrowireProtocol { get; }
    public SpiNandReadProtocol? SpiNandReadProtocol { get; }
    public SpiNandProgrammingProtocol? SpiNandProgrammingProtocol { get; }
    public IReadOnlyList<NorEraseType> EraseTypes { get; } = Array.Empty<NorEraseType>();
    public bool WritesAllowed => Bus switch
    {
        "SPI_NOR" => NorProtocol is not null,
        "I2C_EEPROM" or "I2C_SPD" => I2cEepromProtocol is not null && (!IsImported || I2cOptions?.ByteReadWrite == true),
        "SPI_NAND" => SpiNandProgrammingProtocol is not null,
        "SPI_EEPROM" => SpiEepromProtocol is not null,
        "MICROWIRE" => MicrowireProtocol is not null,
        _ => false
    };
    public string WriteBlockedReason => WritesAllowed ? string.Empty
        : "The programming profile is incomplete or unsupported.";

    /// <summary>True only for a complete, unmasked ID declaration; partial-mask candidate matches do not qualify.</summary>
    public bool HasExactIdMatch(ReadOnlySpan<byte> response)
    {
        foreach (var match in matches)
            if (match.Mask.All(value => value == 0xFF) && match.Value.AsSpan().SequenceEqual(response))
                return true;
        return false;
    }

    internal bool Matches(byte[] response)
    {
        foreach (var match in matches)
        {
            bool equal = true;
            for (int i = 0; i < match.Value.Length; i++)
                equal &= (response[i] & match.Mask[i]) == match.Value[i];
            if (equal) return true;
        }
        return false;
    }

    private static NandFeatureSetting FeatureSetting(JsonElement setting) => new(
        Convert.ToByte(setting.GetProperty("register").GetString(), 16),
        Convert.ToByte(setting.GetProperty("mask").GetString(), 16),
        Convert.ToByte(setting.GetProperty("value").GetString(), 16));

    private static IReadOnlyList<byte> ReadByteValues(JsonElement values)
        => Array.AsReadOnly(values.EnumerateArray()
            .Select(value => Convert.ToByte(value.GetString(), 16)).ToArray());

    private static NorStatusEditorProtocol ParseStatusEditor(JsonElement e)
    {
        var regs = e.GetProperty("registers").EnumerateArray().Select(r =>
        {
            var fields = r.GetProperty("fields").EnumerateArray().Select(f => new NorStatusFieldDescriptor(
                f.GetProperty("key").GetString()!, f.GetProperty("name").GetString()!, f.GetProperty("registerIndex").GetInt32(),
                Convert.ToByte(f.GetProperty("mask").GetString(), 16), f.GetProperty("editable").GetBoolean(),
                f.TryGetProperty("oneTime", out var otp) && otp.GetBoolean())).ToArray();
            return new NorStatusRegisterDescriptor(r.GetProperty("index").GetInt32(), r.GetProperty("name").GetString()!,
                Convert.ToByte(r.GetProperty("readOpcode").GetString(), 16), Convert.ToByte(r.GetProperty("readOnlyMask").GetString(), 16),
                Convert.ToByte(r.GetProperty("editableMask").GetString(), 16), Convert.ToByte(r.GetProperty("oneTimeMask").GetString(), 16), fields);
        }).ToArray();
        return new NorStatusEditorProtocol(e.GetProperty("strategy").GetString()!, Convert.ToByte(e.GetProperty("writeOpcode").GetString(), 16),
            Convert.ToByte(e.GetProperty("writeEnableOpcode").GetString(), 16), Convert.ToByte(e.GetProperty("volatileEnableOpcode").GetString(), 16),
            e.GetProperty("registerCount").GetInt32(), e.GetProperty("volatileWrite").GetBoolean(),
            e.GetProperty("manualTargetConfirmation").GetBoolean(), e.GetProperty("writeTimeoutMs").GetInt32(), regs,
            e.GetProperty("forbiddenWrites").EnumerateArray().Select(rule => new NorStatusWriteRestriction(
                Convert.ToByte(rule.GetProperty("sr1Mask").GetString(), 16),
                Convert.ToByte(rule.GetProperty("sr2Mask").GetString(), 16),
                Convert.ToByte(rule.GetProperty("sr3Mask").GetString(), 16))).ToArray(),
            Convert.ToByte(e.GetProperty("idle1Mask").GetString(), 16),
            Convert.ToByte(e.GetProperty("idle2Mask").GetString(), 16),
            Convert.ToByte(e.GetProperty("idle3Mask").GetString(), 16));
    }
}
