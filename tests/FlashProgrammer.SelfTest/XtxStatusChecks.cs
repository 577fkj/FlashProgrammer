using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class XtxStatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == "XT25Q16D");
        NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
        Check(profile.ActualClockHz == 468750 && profile.ClockIndex == 7 &&
            profile.EditorProtocol.WriteTimeoutMs == 1000 && profile.EditorProtocol.Idle1Mask == 3 &&
            profile.EditorProtocol.Idle2Mask == 0x84 && profile.EditorProtocol.Idle3Mask == 0,
            "selected clock, status-write budget and both suspend flags");
        Check(profile.Registers.Select(x => x.ReadOpcode).SequenceEqual(new byte[] { 5, 0x35, 0x15 }) &&
            profile.Registers.Select(x => x.EditableMask).SequenceEqual(new byte[] { 0x1C, 0, 0 }),
            "three status reads and restricted protection permissions");
        ChipEntry[] splitSuspendSelections = catalog.SelectableChips.Where(x =>
            x.StatusRegisters is { Protocol: "catalog-status-v1" } definition &&
            definition.Registers.Any(r => r.Bits.Any(name => name is "SUS1" or "SUS2"))).ToArray();
        foreach (ChipEntry selection in splitSuspendSelections)
        {
            if (selection.Model == "XT25Q64D")
            {
                await ExpectAsync<NotSupportedException>(() =>
                {
                    _ = NorStatusProfile.FromCatalog(catalog, selection);
                    return Task.CompletedTask;
                });
                continue;
            }
            NorStatusProfile status = NorStatusProfile.FromCatalog(catalog, selection);
            Check(status.EditorProtocol.Idle2Mask == (selection.Model == "GD25B512" ? 0x42 : 0x84),
                selection.Model + " follows its catalog-defined suspend-bit positions");
        }
        int snapshots = 0;
        foreach (byte upper in new byte[] { 0, 0x20, 0x40, 0x60 })
        foreach (byte sr2 in new byte[] { 0, 2, 8, 0x10, 0x18, 0x40, 0x42, 0x5A })
        for (int bp = 0; bp < 8; bp++)
        {
            var before = new NorStatusSnapshot(upper, sr2, 0x40);
            var desired = before with { Sr1 = (byte)(upper | (bp << 2)) };
            var bus = new Simulation(before);
            Check(await NorStatusRegisters.WriteAsync(profile, before, desired, true, bus) == desired,
                "status readback preserves unrelated fields");
            Check(bus.EnableCount == (bp == 0 ? 0 : 1) && bus.Writes.Count == (bp == 0 ? 0 : 1),
                "unchanged snapshots perform no write");
            if (bp != 0)
                Check(bus.Writes.Single().SequenceEqual(new byte[] { 1, desired.Sr1 }),
                    "01h carries one SR1 data byte");
            snapshots++;
        }
        foreach (byte suspended in new byte[] { 4, 0x80, 0x84 })
        {
            var before = new NorStatusSnapshot(0, suspended, 0x40);
            var bus = new Simulation(before);
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, before, before with { Sr1 = 4 }, true, bus));
            Check(bus.EnableCount == 0 && bus.Writes.Count == 0, "suspend flags prevent status writes");
        }
        foreach (byte busy in new byte[] { 1, 2, 3 })
        {
            var before = new NorStatusSnapshot(busy, 0, 0x40);
            var bus = new Simulation(before);
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, before, before with { Sr1 = (byte)(busy | 4) }, true, bus));
            Check(bus.EnableCount == 0 && bus.Writes.Count == 0, "WIP and WEL prevent status writes");
        }
        var initial = new NorStatusSnapshot(0, 0, 0x40);
        for (int register = 0; register < 3; register++)
        for (int bit = 0; bit < 8; bit++)
        {
            if ((profile.Registers[register].EditableMask & (1 << bit)) != 0) continue;
            var desired = register switch
            {
                0 => initial with { Sr1 = (byte)(1 << bit) },
                1 => initial with { Sr2 = (byte)(1 << bit) },
                _ => initial with { Sr3 = (byte)(initial.Sr3 ^ (1 << bit)) }
            };
            var bus = new Simulation(initial);
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, initial, desired, true, bus));
            Check(bus.Transfers == 0, "read-only, OTP and reserved changes precede all transfers");
        }
        var changed = new Simulation(initial with { Sr2 = 2 });
        await ExpectAsync<InvalidOperationException>(() =>
            NorStatusRegisters.WriteAsync(profile, initial, initial with { Sr1 = 4 }, true, changed));
        Check(changed.EnableCount == 0 && changed.Writes.Count == 0, "changed snapshots prevent writes");
        var unconfirmed = new Simulation(initial);
        await ExpectAsync<InvalidOperationException>(() =>
            NorStatusRegisters.WriteAsync(profile, initial, initial with { Sr1 = 4 }, false, unconfirmed));
        Check(unconfirmed.Transfers == 0, "confirmation precedes all transfers");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledBus = new Simulation(initial);
        await ExpectAsync<OperationCanceledException>(() =>
            NorStatusRegisters.WriteAsync(profile, initial, initial with { Sr1 = 4 }, true, cancelledBus, cancelled.Token));
        Check(cancelledBus.Transfers == 0, "cancellation precedes all transfers");
        Console.WriteLine($"PASS: XT25Q16D status commands, {snapshots} preserved snapshots, {splitSuspendSelections.Length} split-suspend selections and write restrictions");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("XTX status check failed: " + message);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class Simulation(NorStatusSnapshot initial) : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public NorStatusSnapshot Snapshot { get; private set; } = initial;
        public int Transfers { get; private set; }
        public int EnableCount { get; private set; }
        public List<byte[]> Writes { get; } = [];

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Transfers++;
            Check(settings is { Clock: 7, Mode: 0, LsbFirst: false }, "standard SPI settings");
            if (kind == SpiTransferKind.Write)
            {
                Check(inputLength == 0, "write-only transaction");
                if (output.SequenceEqual(new byte[] { 6 }))
                {
                    EnableCount++;
                    Snapshot = Snapshot with { Sr1 = (byte)(Snapshot.Sr1 | 2) };
                }
                else
                {
                    Check(output.Length == 2 && output[0] == 1 && (Snapshot.Sr1 & 3) == 2,
                        "one data byte follows WREN");
                    Writes.Add(output.ToArray());
                    Snapshot = Snapshot with { Sr1 = output[1] };
                }
                return Task.FromResult(Array.Empty<byte>());
            }
            Check(kind == SpiTransferKind.FullDuplex && inputLength == output.Length,
                "command and response use one chip-select frame");
            byte[] response = new byte[inputLength];
            if (output[0] == 0x9F)
            {
                Check(output.Length == 4, "JEDEC ID has three response bytes");
                new byte[] { 0x0B, 0x60, 0x15 }.CopyTo(response, 1);
            }
            else
            {
                Check(output.Length == 2, "status read returns one byte");
                response[1] = output[0] switch
                {
                    5 => Snapshot.Sr1, 0x35 => Snapshot.Sr2, 0x15 => Snapshot.Sr3,
                    _ => throw new InvalidOperationException("Unexpected XTX status command.")
                };
            }
            return Task.FromResult(response);
        }
    }
}
