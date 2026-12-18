using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class GigaDeviceVq64StatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == "GD25VQ64C");
        NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
        Check(chip.IdText == "C84217" && chip.CapacityBytes == 8388608 && chip.PageBytes == 256,
            "exact-model identification and geometry");
        Check(profile.Registers.Count == 3 && profile.Registers.Select(x => x.ReadOpcode)
            .SequenceEqual(new byte[] { 5, 0x35, 0x15 }), "three independent status reads");
        Check(profile.Registers.Select(x => x.EditableMask).SequenceEqual(new byte[] { 0x7C, 0, 0 }) &&
            profile.EditorProtocol.Idle2Mask == 0x84 && profile.EditorProtocol.WriteTimeoutMs == 1000,
            "BP-only permissions and both suspension indicators");
        Check(profile.ActualClockHz == 468750 && profile.ClockIndex == 7,
            "configured standard SPI clock");
        int snapshots = 0;
        foreach (int sr2 in Enumerable.Range(0, 256).Where(x => (x & 0x85) == 0))
        foreach (int sr3 in Enumerable.Range(0, 256))
        {
            var before = new NorStatusSnapshot((byte)(sr3 & 0xFC), (byte)sr2, (byte)sr3);
            var desired = before with { Sr1 = (byte)(before.Sr1 ^ 4) };
            var bus = new Simulation(chip, before);
            Check(await NorStatusRegisters.ReadAsync(profile, bus) == before,
                "independent register reads preserve the snapshot");
            Check(await NorStatusRegisters.WriteAsync(profile, before, desired, true, bus) == desired &&
                bus.EnableCount == 1 && bus.Writes.Single().SequenceEqual(new byte[] { 1, desired.Sr1 }) &&
                bus.Snapshot.Sr2 == before.Sr2 && bus.Snapshot.Sr3 == before.Sr3,
                "one-byte 01h write preserves both other registers");
            snapshots++;
        }
        var initial = new NorStatusSnapshot(0, 2, 0x20);
        foreach (int register in new[] { 0, 1, 2 })
        for (int bit = 0; bit < 8; bit++)
        {
            if ((profile.Registers[register].EditableMask & (1 << bit)) != 0) continue;
            var desired = register switch
            {
                0 => initial with { Sr1 = (byte)(initial.Sr1 ^ (1 << bit)) },
                1 => initial with { Sr2 = (byte)(initial.Sr2 ^ (1 << bit)) },
                _ => initial with { Sr3 = (byte)(initial.Sr3 ^ (1 << bit)) }
            };
            var bus = new Simulation(chip, initial);
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, initial, desired, true, bus));
            Check(bus.Transfers == 0, "protected edits are rejected before bus access");
        }
        foreach (byte mask in new byte[] { 4, 0x80, 0x84 })
        {
            var suspended = initial with { Sr2 = mask };
            var bus = new Simulation(chip, suspended);
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, suspended, suspended with { Sr1 = 4 }, true, bus));
            Check(bus.EnableCount == 0 && bus.Writes.Count == 0, "suspension prevents writes");
        }
        var wrongId = new Simulation(chip, initial) { WrongId = true };
        await ExpectAsync<IOException>(() => NorStatusRegisters.ReadAsync(profile, wrongId));
        Check(wrongId.EnableCount == 0 && wrongId.Writes.Count == 0, "incorrect identification prevents writes");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ExpectAsync<OperationCanceledException>(() =>
            NorStatusRegisters.ReadAsync(profile, new Simulation(chip, initial), cancelled.Token));
        Console.WriteLine($"PASS: GD25VQ64C, {snapshots} three-register snapshots, one-byte status writes, permissions, suspension, identification and cancellation");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("GD25VQ64C status check failed: " + message);
    }

    private sealed class Simulation(ChipEntry chip, NorStatusSnapshot initial) : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public NorStatusSnapshot Snapshot { get; private set; } = initial;
        public List<byte[]> Writes { get; } = [];
        public int EnableCount { get; private set; }
        public int Transfers { get; private set; }
        public bool WrongId { get; init; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Transfers++;
            Check(settings is { Clock: 7, Mode: 0, LsbFirst: false }, "standard SPI settings");
            if (kind == SpiTransferKind.Write)
            {
                Check(inputLength == 0, "write-only frame");
                if (output.SequenceEqual(new byte[] { 6 }))
                {
                    EnableCount++;
                    Snapshot = Snapshot with { Sr1 = (byte)(Snapshot.Sr1 | 2) };
                }
                else
                {
                    Check(output.Length == 2 && output[0] == 1 && (Snapshot.Sr1 & 3) == 2,
                        "01h contains exactly one status byte after WREN");
                    Writes.Add(output.ToArray());
                    Snapshot = Snapshot with { Sr1 = output[1] };
                }
                return Task.FromResult(Array.Empty<byte>());
            }
            Check(kind == SpiTransferKind.FullDuplex && inputLength == output.Length, "complete read frame");
            byte[] response = new byte[inputLength];
            if (output[0] == 0x9F)
                (WrongId ? new byte[3] : Convert.FromHexString(chip.IdText)).CopyTo(response, 1);
            else response[1] = output[0] switch
            {
                5 => Snapshot.Sr1, 0x35 => Snapshot.Sr2, 0x15 => Snapshot.Sr3,
                _ => throw new InvalidOperationException("Unexpected GD25VQ64C read opcode.")
            };
            return Task.FromResult(response);
        }
    }
}
