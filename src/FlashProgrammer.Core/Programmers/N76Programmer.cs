using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

public sealed record N76MemoryLayout(int ApromBytes, int LdromBytes);

public static class N76Programmer
{
    public static void Validate(ChipEntry chip, N76IcpSession session)
    {
        if (chip.McuOptions?.Strategy != "n76e-icp" || !chip.HasExactIdMatch(session.Signature))
            throw new IOException("N76E device ID does not match the selected configuration.");
        if (session.Signature[0] == 0xFF) throw new InvalidOperationException("N76E is locked.");
    }

    public static N76MemoryLayout Layout(ChipEntry chip, byte[] config)
    {
        if (chip.McuOptions is not { } options || config.Length != 8) throw new ArgumentException("Invalid N76E configuration.");
        int ldrom = (config[1] & 7) switch { 7 => 0, 6 => 1024, 5 => 2048, 4 => 3072, _ => 4096 };
        if (!options.LdromSizes.Contains(ldrom)) throw new NotSupportedException("Unsupported LDROM partition.");
        return new(options.CodeBytes - ldrom, ldrom);
    }

    public static async Task<byte[]> ReadConfigAsync(ChipEntry chip, N76IcpSession session, CancellationToken token = default)
    {
        Validate(chip, session);
        await session.Send([0xC0, 0, 0], token).ConfigureAwait(false);
        return await ReadBytes(session, 8, token).ConfigureAwait(false);
    }

    public static async Task<byte[]> ReadMemoryAsync(ChipEntry chip, N76IcpSession session, bool ldrom,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        byte[] config = await ReadConfigAsync(chip, session, token).ConfigureAwait(false);
        var layout = Layout(chip, config);
        int start = ldrom ? layout.ApromBytes : 0, length = ldrom ? layout.LdromBytes : layout.ApromBytes;
        if (length == 0) throw new InvalidOperationException("LDROM is disabled in the chip configuration.");
        byte[] data = new byte[length];
        for (int offset = 0; offset < length; offset += chip.McuOptions!.PageBytes)
        {
            int count = Math.Min(chip.McuOptions!.PageBytes, length - offset);
            await session.Send(AddressCommand(start + offset, 0), token).ConfigureAwait(false);
            byte[] page = await ReadBytes(session, count, token).ConfigureAwait(false);
            page.CopyTo(data, offset);
            progress?.Report(offset + count);
        }
        return data;
    }

    public static async Task WriteMemoryAsync(ChipEntry chip, N76IcpSession session, bool ldrom, byte[] data,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        byte[] config = await ReadConfigAsync(chip, session, token).ConfigureAwait(false);
        var layout = Layout(chip, config);
        int start = ldrom ? layout.ApromBytes : 0, length = ldrom ? layout.LdromBytes : layout.ApromBytes;
        if (length == 0 || data.Length != length) throw new ArgumentException("The image length does not match the selected N76E partition.");
        byte[] image = (byte[])data.Clone();
        int pageBytes = chip.McuOptions!.PageBytes;
        for (int offset = 0; offset < length; offset += pageBytes)
        {
            int address = start + offset, count = Math.Min(pageBytes, length - offset);
            await session.Send(AddressCommand(address, 0x22), token).ConfigureAwait(false);
            await session.Send([0xFF], token).ConfigureAwait(false);
            await Task.Delay(5, token).ConfigureAwait(false);
            await session.Send(AddressCommand(address, 0x21), token).ConfigureAwait(false);
            await session.Send(image.AsSpan(offset, count).ToArray(), token).ConfigureAwait(false);
            await Task.Delay(1, token).ConfigureAwait(false);
            await session.Send(AddressCommand(address, 0), token).ConfigureAwait(false);
            byte[] actual = await ReadBytes(session, count, token).ConfigureAwait(false);
            if (!image.AsSpan(offset, count).SequenceEqual(actual)) throw new IOException($"N76E verification failed at 0x{address:X4}.");
            progress?.Report(offset + count);
        }
    }

    public static async Task WriteConfigAsync(ChipEntry chip, N76IcpSession session, byte[] expected, byte[] desired,
        CancellationToken token = default)
    {
        Validate(chip, session);
        expected = (byte[])expected.Clone(); desired = (byte[])desired.Clone();
        if (expected.Length != 8 || desired.Length != chip.McuOptions!.ConfigBytes)
            throw new ArgumentException("Invalid N76E configuration length.");
        byte[] current = await ReadConfigAsync(chip, session, token).ConfigureAwait(false);
        if (!current.AsSpan().SequenceEqual(expected)) throw new IOException("N76E configuration changed; read it again.");
        for (int i = 0; i < desired.Length; i++)
            if (((desired[i] ^ expected[i]) & ~AvrProgrammer.WritableMask(chip.McuOptions!.Registers[i])) != 0)
                throw new InvalidOperationException("Reserved N76E configuration bits cannot be changed.");
        if (desired[4] is not (0xFF or 0x5F or 0x0F) && desired[4] != expected[4])
            throw new InvalidOperationException("Unsupported watchdog configuration.");
        desired.CopyTo(current, 0);
        _ = Layout(chip, current);
        token.ThrowIfCancellationRequested();
        await session.Send([0xC0, 0, 0x22], CancellationToken.None).ConfigureAwait(false);
        await session.Send([0xFF], CancellationToken.None).ConfigureAwait(false);
        // Finish the erased configuration even when cancellation arrives during the erase interval.
        await Task.Delay(5, CancellationToken.None).ConfigureAwait(false);
        await session.Restart(CancellationToken.None).ConfigureAwait(false);
        await session.Send([0xC0, 0, 0x21], CancellationToken.None).ConfigureAwait(false);
        await session.Send(current, CancellationToken.None).ConfigureAwait(false);
        await Task.Delay(1, CancellationToken.None).ConfigureAwait(false);
        byte[] actual = await ReadConfigAsync(chip, session, CancellationToken.None).ConfigureAwait(false);
        if (!actual.AsSpan().SequenceEqual(current)) throw new IOException("N76E configuration verification failed.");
        token.ThrowIfCancellationRequested();
    }

    public static byte[] AddressCommand(int address, byte opcode)
    {
        if (address is < 0 or >= 65536 || opcode is not (0 or 0x21 or 0x22)) throw new ArgumentOutOfRangeException(nameof(address));
        int command = (address << 6) | opcode;
        return [(byte)(command >> 16), (byte)(command >> 8), (byte)command];
    }

    private static async Task<byte[]> ReadBytes(N76IcpSession session, int length, CancellationToken token)
    {
        byte[] result = new byte[length];
        for (int i = 0; i < length; i++) { token.ThrowIfCancellationRequested(); result[i] = await session.Read(token).ConfigureAwait(false); }
        return result;
    }
}
