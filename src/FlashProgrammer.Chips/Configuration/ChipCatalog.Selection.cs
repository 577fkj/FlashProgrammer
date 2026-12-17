using System.Text.Json;

namespace FlashProgrammer.Chips;

public sealed partial class ChipEntry
{
    internal ChipEntry(JsonElement chip) : this(chip.GetProperty("key").GetString()!,
        chip.GetProperty("manufacturer").GetString()!, chip.GetProperty("model").GetString()!,
        chip.GetProperty("bus").GetString()!, "", chip.GetProperty("geometry").GetProperty("capacityBytes").GetInt64(),
        chip.GetProperty("geometry").GetProperty("pageBytes").GetInt64(), chip.GetProperty("voltageMv").GetProperty("selected").GetInt32())
    {
        StatusRegisters = ChipStatusDefinition.Parse(chip);
        ParseFeatures(chip);
        ClockHz = chip.GetProperty("clockHz").GetInt32();
        matches = chip.GetProperty("idMatch").EnumerateArray().Select(match => (
            Convert.FromHexString(match.GetProperty("value").GetString()!),
            Convert.FromHexString(match.GetProperty("mask").GetString()!))).ToArray();
        if (chip.TryGetProperty("i2cRead", out JsonElement p))
            I2cEepromProtocol = new(checked((byte)p.GetProperty("baseAddress7Bit").GetInt32()),
                p.GetProperty("wordAddressBytes").GetInt32(), p.GetProperty("wordAddressBits").GetInt32(),
                p.GetProperty("bankAddressBits").GetInt32(), p.GetProperty("pinAddressBits").GetInt32(),
                p.GetProperty("writeCompletion").GetString()!, p.GetProperty("writeCycleTimeoutMs").GetInt32(),
                p.GetProperty("bankBitsLow").GetBoolean(),
                p.TryGetProperty("controlByteAddressBits", out JsonElement directBits) ? directBits.GetInt32() : 0,
                p.TryGetProperty("pageSelectStrategy", out JsonElement pageSelect) ? pageSelect.GetString() : null);
    }

    internal ChipEntry(string key, string manufacturer, string model, string bus, string id,
        long capacity, long page, int voltage, I2cEepromChipProtocol? i2cProtocol = null)
    {
        Key = key; Manufacturer = manufacturer; Model = model; Bus = bus; ProfileName = "";
        CapacityBytes = capacity; PageBytes = page; VoltageSelectedMv = voltage;
        IsImported = true;
        I2cEepromProtocol = i2cProtocol;
        if (i2cProtocol is not null) ClockHz = 100_000;
        if (bus == "SPI_NOR" && capacity is > 0 and <= 16_777_216)
        {
            ReadOpcode = "03";
            AddressStrategy = "3-byte";
            ClockHz = 468_750;
        }
        matches = id.Length > 0 && id.Length % 2 == 0 && id.All(Uri.IsHexDigit)
            ? [(Convert.FromHexString(id), Enumerable.Repeat((byte)255, id.Length / 2).ToArray())] : [];
    }
}
