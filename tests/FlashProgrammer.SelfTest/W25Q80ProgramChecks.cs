using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class W25Q80ProgramChecks
{
    public static async Task RunAsync(ChipCatalog catalog)
    {
        ChipEntry chip = catalog.Chips.Single(x => x.Model == "W25Q80BV/W25Q80DV");
        NorProgramProfile profile = NorProgramProfile.FromCatalog(catalog, chip);
        Check(profile.CapacityBytes == 1048576 && profile.PageBytes == 256 &&
            profile.ActualClockHz == 468750 && profile.ClockIndex == 7 &&
            profile.AddressStrategy == NorAddressStrategy.ThreeByte &&
            profile.ProgramTimeoutMs == 1000, "selected geometry, clock and program budget");
        Check(profile.EraseOperations.Select(x => (x.SizeBytes, x.Opcode, x.TimeoutMs))
            .SequenceEqual(new[] { (4096L, (byte)0x20, 2000), (32768L, (byte)0x52, 4000), (65536L, (byte)0xD8, 8000) }),
            "three documented erase operations and host budgets");
        var bus = new MemoryBus();
        byte[] image = Enumerable.Repeat((byte)0xA5, 300).ToArray();
        using (var stream = new MemoryStream(image))
        {
            long written = await NorProgrammer.ProgramAsync(profile, 250, stream, 0, image.Length, bus.SendAsync, bus.ReadAsync);
            Check(written == image.Length && bus.Memory.AsSpan(250, image.Length).SequenceEqual(image),
                "cross-page programming and readback");
            Check(bus.ProgramFrames.Select(x => x.Length - 4).SequenceEqual(new[] { 6, 256, 38 }),
                "page boundaries limit every frame");
        }
        byte[] tail = [0x12, 0x34];
        using (var stream = new MemoryStream(tail))
        {
            long written = await NorProgrammer.ProgramAsync(profile, 1048574, stream, 0, 2, bus.SendAsync, bus.ReadAsync);
            Check(written == 2 && bus.Memory.AsSpan(1048574).SequenceEqual(tail), "last-address program frame");
        }
        foreach (NorEraseOperation erase in profile.EraseOperations)
        {
            Array.Fill(bus.Memory, (byte)0);
            bus.Memory[checked((int)erase.SizeBytes)] = 0x5A;
            long erased = await NorProgrammer.EraseAsync(profile, 0, erase.SizeBytes, erase, bus.SendAsync, bus.ReadAsync);
            Check(erased == erase.SizeBytes && bus.Memory.Take(checked((int)erase.SizeBytes)).All(x => x == 0xFF) &&
                bus.Memory[checked((int)erase.SizeBytes)] == 0x5A && bus.EraseFrames[^1][0] == erase.Opcode,
                "aligned erase changes only its requested range");
        }
        bus.Memory[0] = 0;
        int count = bus.ProgramFrames.Count;
        using (var stream = new MemoryStream(new byte[] { 0xFF }))
        {
            await ExpectAsync<InvalidOperationException>(() =>
                NorProgrammer.ProgramAsync(profile, 0, stream, 0, 1, bus.SendAsync, bus.ReadAsync));
            Check(bus.ProgramFrames.Count == count, "preflight rejects zero-to-one changes");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using (var stream = new MemoryStream(tail))
            await ExpectAsync<OperationCanceledException>(() =>
                NorProgrammer.ProgramAsync(profile, 100, stream, 0, 2, bus.SendAsync, bus.ReadAsync, token: cancelled.Token));
        Check(bus.ProgramFrames.Count == count, "cancellation precedes programming");
        Console.WriteLine("PASS: W25Q80BV/DV three-byte program profile, page boundaries, last address, three erase sizes and preflight checks");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("W25Q80 program check failed: " + message);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class MemoryBus
    {
        public byte[] Memory { get; } = Enumerable.Repeat((byte)0xFF, 1048576).ToArray();
        public List<byte[]> ProgramFrames { get; } = [];
        public List<byte[]> EraseFrames { get; } = [];
        private byte status;

        public Task<byte[]> ReadAsync(uint address, int count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Memory.AsSpan(checked((int)address), count).ToArray());
        }

        public Task<byte[]> SendAsync(byte[] output, int inputLength, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (output.SequenceEqual(new byte[] { 5 }))
            {
                Check(inputLength == 1, "single status byte");
                return Task.FromResult(new[] { status });
            }
            Check(inputLength == 0, "write-only frame");
            if (output.SequenceEqual(new byte[] { 6 }))
            {
                status = 2;
                return Task.FromResult(Array.Empty<byte>());
            }
            Check(output.Length >= 4 && status == 2, "WREN and three address bytes precede mutation");
            int address = (output[1] << 16) | (output[2] << 8) | output[3];
            if (output[0] == 2)
            {
                int count = output.Length - 4;
                Check(count is >= 1 and <= 256 && (address & 255) + count <= 256, "program frame stays within one page");
                for (int i = 0; i < count; i++) Memory[address + i] &= output[i + 4];
                ProgramFrames.Add(output.ToArray());
            }
            else
            {
                int size = output[0] switch { 0x20 => 4096, 0x52 => 32768, 0xD8 => 65536, _ => 0 };
                Check(size != 0 && output.Length == 4 && address % size == 0, "documented aligned erase frame");
                Array.Fill(Memory, (byte)0xFF, address, size);
                EraseFrames.Add(output.ToArray());
            }
            status = 0;
            return Task.FromResult(Array.Empty<byte>());
        }
    }
}
