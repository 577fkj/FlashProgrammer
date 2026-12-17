using System.Text.Json;

namespace FlashProgrammer.Chips;

internal static partial class CatalogValidator
{
    private static void CheckFeatures(JsonElement chip, JsonElement f, string path)
    {
        Object(f, path, "", "i2c avr mcu");
        string bus = chip.GetProperty("bus").GetString()!;
        if (f.TryGetProperty("i2c", out JsonElement i))
        {
            Need(bus is "I2C_EEPROM" or "I2C_SPD", path, "I2C options require an I2C chip");
            Object(i, path, "byteReadWrite address", "protection");
            foreach (string n in Words("byteReadWrite address")) Need(i.GetProperty(n).ValueKind is JsonValueKind.True or JsonValueKind.False, path, "expected a boolean");
            if (chip.TryGetProperty("i2cRead", out JsonElement read) && read.TryGetProperty("controlByteAddressBits", out _))
                Need(!i.GetProperty("address").GetBoolean(), path, "control-byte addressed EEPROMs have no configurable device address");
            if (i.GetProperty("byteReadWrite").GetBoolean() || i.GetProperty("address").GetBoolean())
            {
                Need((bus is "I2C_EEPROM" or "I2C_SPD") && (chip.TryGetProperty("profile", out _) || chip.TryGetProperty("i2cRead", out _)), path, "I2C transfers require a validated address profile");
                long page = N(chip.GetProperty("geometry"), "pageBytes", path, 1, 256);
                Need((page & (page - 1)) == 0, path, "I2C page size must be a power of two");
            }
            if (i.TryGetProperty("protection", out JsonElement p))
            {
                Is(p, path, "spd-reversible");
                Need(bus == "I2C_SPD" && ChipEntry.SupportsReversibleSpdProtection(chip.GetProperty("model").GetString()), path, "unsupported SPD protection target");
            }
        }
        if (f.TryGetProperty("avr", out JsonElement a))
        {
            Need(bus == "AVR", path, "AVR options require AVR");
            Object(a, path, "eepromBytes eepromPageBytes clockHz registers", "eepromWriteDelayMs");
            long size = N(a, "eepromBytes", path, 0, 8192);
            N(a, "eepromPageBytes", path, 1, Math.Max(1, size));
            if (a.TryGetProperty("eepromWriteDelayMs", out _)) N(a, "eepromWriteDelayMs", path, 10, 1000);
            var clocks = new HashSet<long>();
            foreach (JsonElement c in Items(a.GetProperty("clockHz"), path, 1)) Need(clocks.Add(Number(c, path, 1000, 2000000)), path, "duplicate clock");
            Need(clocks.Count <= 8, path, "too many clocks");
            var names = new HashSet<string>();
            foreach (JsonElement r in Items(a.GetProperty("registers"), path))
            {
                Object(r, path, "name bits writable");
                string name = Choice(r.GetProperty("name"), path, "low", "high", "ext", "lock");
                Need(names.Add(name), path, "duplicate register");
                Need(r.GetProperty("bits").ValueKind == JsonValueKind.Array && r.GetProperty("bits").GetArrayLength() == 8, path, "eight bit names required");
                foreach (JsonElement b in r.GetProperty("bits").EnumerateArray()) Need(b.ValueKind == JsonValueKind.String, path, "expected bit name");
                Need(r.GetProperty("writable").ValueKind is JsonValueKind.True or JsonValueKind.False, path, "expected boolean");
                Need(name != "lock" || !r.GetProperty("writable").GetBoolean(), path, "lock byte is read-only");
            }
        }
        if (f.TryGetProperty("mcu", out JsonElement m))
        {
            Need(bus == "MCU" && chip.GetProperty("model").GetString() is "N76E003" or "N76E003_locked" or "N76E616" or "N76E885", path, "unsupported MCU");
            Object(m, path, "strategy codeBytes pageBytes ldromSizes configBytes registers");
            Is(m.GetProperty("strategy"), path, "n76e-icp");
            Need(N(m, "codeBytes", path, 1, 65536) == chip.GetProperty("geometry").GetProperty("capacityBytes").GetInt64(), path, "code capacity mismatch");
            long page = N(m, "pageBytes", path, 128, 256);
            Need(page is 128 or 256 && page == chip.GetProperty("geometry").GetProperty("pageBytes").GetInt64(), path, "page mismatch");
            N(m, "configBytes", path, 5, 5);
            Need(Items(m.GetProperty("ldromSizes"), path).Select(x => Number(x, path, 0, 4096)).SequenceEqual(new long[] { 0, 1024, 2048, 3072, 4096 }), path, "unsupported LDROM layout");
            JsonElement[] registers = Items(m.GetProperty("registers"), path, 5);
            Need(registers.Length == 5, path, "five configuration registers required");
            int[] masks = [0xB6, 7, chip.GetProperty("model").GetString() == "N76E885" ? 0xFC : 0xBC, 0, 0xF0];
            for (int index = 0; index < registers.Length; index++)
            {
                JsonElement r = registers[index];
                Object(r, path, "name bits writable");
                Is(r.GetProperty("name"), path, $"CONFIG{index}");
                JsonElement[] bits = Items(r.GetProperty("bits"), path, 8);
                Need(bits.Length == 8, path, "eight bit names required");
                int mask = 0;
                for (int bit = 0; bit < 8; bit++)
                {
                    Need(bits[bit].ValueKind == JsonValueKind.String, path, "expected bit name");
                    if (!string.IsNullOrWhiteSpace(bits[bit].GetString())) mask |= 1 << bit;
                }
                Need(mask == masks[index], path, "unsupported configuration bit mask");
                Need(r.GetProperty("writable").ValueKind == (mask == 0 ? JsonValueKind.False : JsonValueKind.True), path, "invalid register write permission");
            }
        }
    }
}
