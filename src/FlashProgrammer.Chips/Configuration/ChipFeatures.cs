using System.Text.Json;

namespace FlashProgrammer.Chips;

public sealed record I2cChipOptions(bool ByteReadWrite, bool Address, string? Protection);
public sealed record ControllerRegister(string Name, IReadOnlyList<string> Bits, bool Writable);
public sealed record AvrChipOptions(int EepromBytes, int EepromPageBytes, IReadOnlyList<int> ClockHz,
    IReadOnlyList<ControllerRegister> Registers, int EepromWriteDelayMs = 10);
public sealed record McuChipOptions(string Strategy, int CodeBytes, int PageBytes, IReadOnlyList<int> LdromSizes, int ConfigBytes,
    IReadOnlyList<ControllerRegister> Registers);

public sealed partial class ChipEntry
{
    public I2cChipOptions? I2cOptions { get; private set; }
    public bool CanClearSpdProtection => Bus == "I2C_SPD" && I2cOptions?.Protection == "spd-reversible" &&
        SupportsReversibleSpdProtection(Model);

    // AT34C02 uses the same device code to set permanent protection (Atmel 0958Q, p. 10).
    internal static bool SupportsReversibleSpdProtection(string? model) => model is "AT34C04" or "M34E02" or "M34E04";

    public AvrChipOptions? AvrOptions { get; private set; }
    public McuChipOptions? McuOptions { get; private set; }

    private void ParseFeatures(JsonElement chip)
    {
        if (!chip.TryGetProperty("features", out JsonElement f)) return;
        if (f.TryGetProperty("i2c", out JsonElement i))
            I2cOptions = new(i.GetProperty("byteReadWrite").GetBoolean(), i.GetProperty("address").GetBoolean(),
                i.TryGetProperty("protection", out JsonElement p) ? p.GetString() : null);
        if (f.TryGetProperty("avr", out JsonElement a))
            AvrOptions = new(a.GetProperty("eepromBytes").GetInt32(), a.GetProperty("eepromPageBytes").GetInt32(),
                Array.AsReadOnly(a.GetProperty("clockHz").EnumerateArray().Select(x => x.GetInt32()).ToArray()),
                Array.AsReadOnly(a.GetProperty("registers").EnumerateArray().Select(r => new ControllerRegister(
                    r.GetProperty("name").GetString()!, Array.AsReadOnly(r.GetProperty("bits").EnumerateArray().Select(x => x.GetString()!).ToArray()),
                    r.GetProperty("writable").GetBoolean())).ToArray()),
                a.TryGetProperty("eepromWriteDelayMs", out JsonElement delay) ? delay.GetInt32() : 10);
        if (f.TryGetProperty("mcu", out JsonElement m))
            McuOptions = new(m.GetProperty("strategy").GetString()!, m.GetProperty("codeBytes").GetInt32(), m.GetProperty("pageBytes").GetInt32(),
                Array.AsReadOnly(m.GetProperty("ldromSizes").EnumerateArray().Select(x => x.GetInt32()).ToArray()), m.GetProperty("configBytes").GetInt32(),
                Array.AsReadOnly(m.GetProperty("registers").EnumerateArray().Select(r => new ControllerRegister(
                    r.GetProperty("name").GetString()!, Array.AsReadOnly(r.GetProperty("bits").EnumerateArray().Select(x => x.GetString()!).ToArray()),
                    r.GetProperty("writable").GetBoolean())).ToArray()));
    }
}
