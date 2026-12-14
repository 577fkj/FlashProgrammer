using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

public static class AvrProgrammer
{
    public static void Validate(ChipEntry chip, AvrIspSession session)
    {
        if (chip.AvrOptions is null || !chip.HasExactIdMatch(session.Signature))
            throw new IOException("AVR signature does not match the selected configuration.");
    }

    public static async Task<byte[]> ReadEepromAsync(ChipEntry chip, AvrIspSession session,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        Validate(chip, session);
        int size = chip.AvrOptions!.EepromBytes;
        if (size <= 0) throw new NotSupportedException("No EEPROM is configured.");
        byte[] data = new byte[size];
        for (int address = 0; address < size; address++)
        {
            data[address] = await Command(session, [0xA0, (byte)(address >> 8), (byte)address, 0], token).ConfigureAwait(false);
            progress?.Report(address + 1);
        }
        return data;
    }

    public static async Task WriteEepromAsync(ChipEntry chip, AvrIspSession session, byte[] data,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        Validate(chip, session);
        if (data.Length <= 0 || data.Length != chip.AvrOptions!.EepromBytes)
            throw new ArgumentException("The EEPROM image length does not match the chip.", nameof(data));
        byte[] image = (byte[])data.Clone();
        for (int address = 0; address < image.Length; address++)
        {
            await Command(session, [0xC0, (byte)(address >> 8), (byte)address, image[address]], token).ConfigureAwait(false);
            await Task.Delay(chip.AvrOptions.EepromWriteDelayMs, token).ConfigureAwait(false);
            byte actual = await Command(session, [0xA0, (byte)(address >> 8), (byte)address, 0], token).ConfigureAwait(false);
            if (actual != image[address]) throw new IOException($"AVR EEPROM verification failed at 0x{address:X4}.");
            progress?.Report(address + 1);
        }
    }

    public static async Task<byte[]> ReadRegistersAsync(ChipEntry chip, AvrIspSession session, CancellationToken token = default)
    {
        Validate(chip, session);
        var registers = chip.AvrOptions!.Registers;
        byte[] result = new byte[registers.Count];
        for (int i = 0; i < registers.Count; i++)
            result[i] = await ReadRegister(session, registers[i].Name, token).ConfigureAwait(false);
        return result;
    }

    public static async Task WriteRegistersAsync(ChipEntry chip, AvrIspSession session, byte[] expected, byte[] desired,
        CancellationToken token = default)
    {
        Validate(chip, session);
        var registers = chip.AvrOptions!.Registers;
        expected = (byte[])expected.Clone(); desired = (byte[])desired.Clone();
        if (expected.Length != registers.Count || desired.Length != registers.Count)
            throw new ArgumentException("Invalid AVR configuration length.");
        byte[] current = await ReadRegistersAsync(chip, session, token).ConfigureAwait(false);
        if (!current.AsSpan().SequenceEqual(expected)) throw new IOException("AVR configuration changed; read it again.");
        for (int i = 0; i < registers.Count; i++)
        {
            byte mask = WritableMask(registers[i]);
            if (((desired[i] ^ expected[i]) & ~mask) != 0) throw new InvalidOperationException("Read-only or reserved AVR bits cannot be changed.");
        }
        // Program the clock and reset-related bytes last, after other verified settings.
        foreach (string name in new[] { "ext", "high", "low" })
        {
            int index = Enumerable.Range(0, registers.Count).FirstOrDefault(i => registers[i].Name == name, -1);
            if (index < 0 || expected[index] == desired[index]) continue;
            byte opcode = name switch { "low" => 0xA0, "high" => 0xA8, _ => 0xA4 };
            await Command(session, [0xAC, opcode, 0, desired[index]], token).ConfigureAwait(false);
            await Task.Delay(10, token).ConfigureAwait(false);
            if (await ReadRegister(session, name, token).ConfigureAwait(false) != desired[index])
                throw new IOException($"AVR {name} verification failed.");
        }
    }

    public static byte WritableMask(ControllerRegister register)
        // Preserve ISP enable, HVB/HVE test oscillator settings and explicitly reserved bits.
        => register.Writable ? (byte)register.Bits.Select((name, bit) =>
            string.IsNullOrWhiteSpace(name) || name is "SPIEN" or "OSCSEL0" or "OSCSEL1" or "RESERVED" ? 0 : 1 << bit).Sum() : (byte)0;

    private static Task<byte> ReadRegister(AvrIspSession s, string name, CancellationToken token)
        => Command(s, name switch
        {
            "low" => [0x50, 0, 0, 0], "high" => [0x58, 8, 0, 0],
            "ext" => [0x50, 8, 0, 0], "lock" => [0x58, 0, 0, 0],
            _ => throw new NotSupportedException("Unknown AVR register.")
        }, token);

    private static async Task<byte> Command(AvrIspSession session, byte[] command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] response = await session.Transfer(command, token).ConfigureAwait(false);
        if (response.Length != 4) throw new IOException("Incomplete AVR ISP response.");
        return response[3];
    }
}
