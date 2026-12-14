using System.Text.Json;

namespace FlashProgrammer.Chips;

internal static partial class CatalogValidator
{
    private static void CheckStatusDefinition(JsonElement value, string bus, string path)
    {
        Need(bus is "SPI_NOR" or "SPI_NAND" or "SPI_EEPROM" or "SPI_FRAM", path, "status definitions require an SPI memory bus");
        Object(value, path, "source model match regtype registers writeCommands", "protocol");
        if (bus == "SPI_NOR")
        {
            Need(value.TryGetProperty("protocol", out _), At(path, "protocol"), "NOR status protocol is required");
            Choice(value.GetProperty("protocol"), At(path, "protocol"), "catalog-status-v1",
                "w25q64jv-iq-volatile-v1", "gd25q80c-status-v1", "w25q32bv-status-v1", "datasheet-only");
        }
        Text(value.GetProperty("source"), At(path, "source"));
        Text(value.GetProperty("model"), At(path, "model"));
        Choice(value.GetProperty("match"), At(path, "match"), "id", "model", "manufacturer-default", "default");
        long kind = N(value, "regtype", path, 0, 10);
        Need(bus == "SPI_NAND" ? kind == 10 : bus is "SPI_EEPROM" or "SPI_FRAM" ? kind == 0 : kind is >= 1 and <= 8,
            path, "register category does not match the bus");
        var indices = new HashSet<long>();
        foreach (JsonElement register in Items(value.GetProperty("registers"), At(path, "registers"), 1))
        {
            Object(register, path, "index name readCommand readLength readByteIndex bits", "readOnlyMask editableMask oneTimeMask");
            Need(indices.Add(N(register, "index", path, 0, 2)), path, "duplicate register index");
            Text(register.GetProperty("name"), path);
            Hex(register.GetProperty("readCommand"), path, 1, 2);
            long length = N(register, "readLength", path, 1, 2);
            N(register, "readByteIndex", path, 0, length - 1);
            JsonElement bits = register.GetProperty("bits");
            Need(bits.ValueKind == JsonValueKind.Array && bits.GetArrayLength() == 8, path, "each register requires eight bit names");
            foreach (JsonElement bit in bits.EnumerateArray()) Need(bit.ValueKind == JsonValueKind.String, path, "expected a bit name string");
            if (register.TryGetProperty("editableMask", out _) || register.TryGetProperty("readOnlyMask", out _) ||
                register.TryGetProperty("oneTimeMask", out _))
            {
                foreach (string field in new[] { "readOnlyMask", "editableMask", "oneTimeMask" })
                    Need(register.TryGetProperty(field, out _), At(path, field), "all register permission masks are required");
                byte readOnly = Octet(register.GetProperty("readOnlyMask"), path),
                    editable = Octet(register.GetProperty("editableMask"), path), otp = Octet(register.GetProperty("oneTimeMask"), path);
                Need((readOnly | editable | otp) == 0xFF && (readOnly & editable) == 0 &&
                    (readOnly & otp) == 0 && (editable & otp) == 0, path, "register permission masks must be disjoint and cover all bits");
                Need(bus == "SPI_NOR" && (register.GetProperty("index").GetInt32() != 0 || (readOnly & 3) == 3),
                    path, "NOR BUSY and WEL must remain read-only");
                for (int bit = 0; bit < 8; bit++)
                {
                    string name = bits[bit].GetString()!;
                    Need(value.GetProperty("protocol").GetString() != "catalog-status-v1" ||
                        (editable & (1 << bit)) == 0 || name is "BP0" or "BP1" or "BP2" or "BP3" or "BP4" or "CMP",
                        path, "source register permissions allow protection fields only; other fields require a typed status protocol");
                }
            }
        }
        Need(indices.Contains(0), path, "the first register is required");
        int count = 0;
        foreach (JsonElement write in Items(value.GetProperty("writeCommands"), At(path, "writeCommands")))
        {
            Need(++count <= 3, path, "at most three write commands are supported");
            Object(write, path, "command registers");
            Hex(write.GetProperty("command"), path, 1, 2);
            var targets = new HashSet<long>();
            foreach (JsonElement index in Items(write.GetProperty("registers"), path, 1))
            {
                long target = Number(index, path, 0, 2);
                Need(targets.Add(target), path, "duplicate write register index");
            }
        }
        Need(count != 0 || value.GetProperty("registers").EnumerateArray().All(register =>
            !register.TryGetProperty("editableMask", out var mask) || Octet(mask, path) == 0),
            path, "read-only status definitions cannot declare editable bits");
        if (bus == "SPI_NOR" && value.GetProperty("protocol").GetString() == "datasheet-only")
            Need(value.GetProperty("source").GetString() == "Datasheet" && count == 0 &&
                value.GetProperty("registers").EnumerateArray().All(register =>
                    register.TryGetProperty("readOnlyMask", out var mask) && Octet(mask, path) == 0xFF),
                path, "datasheet-only definitions require read-only permissions and no write commands");
    }
}
