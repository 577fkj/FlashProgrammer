using System.Text.Json;

namespace FlashProgrammer.Chips;

public sealed record ChipStatusRegisterDefinition(int Index, string Name, string ReadCommand,
    int ReadLength, int ReadByteIndex, IReadOnlyList<string> Bits,
    byte? ReadOnlyMask = null, byte? EditableMask = null, byte? OneTimeMask = null);
public sealed record ChipStatusWriteDefinition(string Command, IReadOnlyList<int> Registers);
public sealed record ChipStatusDefinition(string Source, string Model, string Match, int Regtype,
    IReadOnlyList<ChipStatusRegisterDefinition> Registers, IReadOnlyList<ChipStatusWriteDefinition> WriteCommands,
    string? Protocol = null)
{
    internal static ChipStatusDefinition? Parse(JsonElement chip)
    {
        if (!chip.TryGetProperty("statusRegisters", out JsonElement value)) return null;
        return new(value.GetProperty("source").GetString()!, value.GetProperty("model").GetString()!,
            value.GetProperty("match").GetString()!, value.GetProperty("regtype").GetInt32(),
            Array.AsReadOnly(value.GetProperty("registers").EnumerateArray().Select(r => new ChipStatusRegisterDefinition(
                r.GetProperty("index").GetInt32(), r.GetProperty("name").GetString()!, r.GetProperty("readCommand").GetString()!,
                r.GetProperty("readLength").GetInt32(), r.GetProperty("readByteIndex").GetInt32(),
                Array.AsReadOnly(r.GetProperty("bits").EnumerateArray().Select(b => b.GetString()!).ToArray()),
                r.TryGetProperty("readOnlyMask", out var readOnly) ? Convert.ToByte(readOnly.GetString(), 16) : null,
                r.TryGetProperty("editableMask", out var editable) ? Convert.ToByte(editable.GetString(), 16) : null,
                r.TryGetProperty("oneTimeMask", out var oneTime) ? Convert.ToByte(oneTime.GetString(), 16) : null)).ToArray()),
            Array.AsReadOnly(value.GetProperty("writeCommands").EnumerateArray().Select(w => new ChipStatusWriteDefinition(
                w.GetProperty("command").GetString()!, Array.AsReadOnly(w.GetProperty("registers").EnumerateArray().Select(i => i.GetInt32()).ToArray()))).ToArray()),
            value.TryGetProperty("protocol", out var protocol) ? protocol.GetString() : null);
    }
}

public sealed partial class ChipEntry
{
    public ChipStatusDefinition? StatusRegisters { get; }
}
