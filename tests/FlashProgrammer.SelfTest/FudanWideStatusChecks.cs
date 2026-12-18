using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class FudanWideStatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        (string Model, string Id, int Registers)[] cases = [
            ("FM25W01", "A12811", 2), ("FM25W02", "A12812", 2), ("FM25W04", "A12813", 2),
            ("FM25W08", "A12814", 2), ("FM25W16", "A12815", 2), ("FM25W32", "A12816", 2),
            ("FM25W128", "A12818", 3)
        ];
        foreach (var item in cases)
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == item.Model);
            await CheckModelAsync(catalog, chip, item.Id, item.Registers);
        }
        Console.WriteLine("PASS: 7 Fudan FM25W models, 1792 status snapshots, read-only transactions, identity mismatch and cancellation");
    }

    private static async Task CheckModelAsync(ChipCatalog catalog, ChipEntry chip, string id, int registers)
    {
        NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
        Check(chip.Manufacturer == "Fudan" && chip.IdText == id && profile.Registers.Count == registers && !profile.CanWriteProtection,
            "original manufacturer, identification and register count");
        byte[] opcodes = registers == 3 ? [0x05, 0x35, 0x15] : [0x05, 0x35];
        Check(profile.Registers.Select(x => x.ReadOpcode).SequenceEqual(opcodes) &&
            profile.Registers.All(x => x.ReadOnlyMask == 0xFF && x.EditableMask == 0 && x.OneTimeMask == 0),
            "one-byte read commands preserve every status bit");
        Check(profile.ClockIndex == 7 && profile.ActualClockHz == 468750, "catalog status clock");
        for (int value = 0; value < 256; value++)
        {
            var expected = new NorStatusSnapshot((byte)value, (byte)(value ^ 0xFF), registers == 3 ? (byte)(value ^ 0x55) : (byte)0);
            var bus = new Simulation(expected, id, registers);
            Check(await NorStatusRegisters.ReadAsync(profile, bus) == expected, "every configured status byte");
            Check(bus.Transfers == registers + 1, "one identity read followed by the configured status reads");
            await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(
                profile, expected, expected with { Sr1 = (byte)(expected.Sr1 ^ 4) }, true, bus));
            Check(bus.Transfers == registers + 1, "status changes are rejected before another transfer");
            if (registers == 3)
            {
                await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(
                    profile, expected, expected with { Sr3 = (byte)(expected.Sr3 ^ 8) }, true, bus));
                Check(bus.Transfers == registers + 1, "third-register changes are rejected before another transfer");
            }
        }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var canceledBus = new Simulation(new NorStatusSnapshot(0, 0, 0), id, registers);
        await ExpectAsync<OperationCanceledException>(() => NorStatusRegisters.ReadAsync(profile, canceledBus, canceled.Token));
        Check(canceledBus.Transfers == 0, "cancellation precedes transfers");
        var mismatchBus = new Simulation(new NorStatusSnapshot(0, 0, 0), id, registers, matchingId: false);
        await ExpectAsync<IOException>(() => NorStatusRegisters.ReadAsync(profile, mismatchBus));
        Check(mismatchBus.Transfers == 1, "identity mismatch precedes status reads");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Fudan wide-range status check failed: " + message);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class Simulation(NorStatusSnapshot status, string id, int registers, bool matchingId = true) : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public int Transfers { get; private set; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Transfers++;
            Check(settings is { Clock: 7, Mode: 0, LsbFirst: false }, "standard SPI settings");
            Check(kind == SpiTransferKind.FullDuplex && inputLength == output.Length, "full-duplex read frame");
            var response = new byte[inputLength];
            if (output[0] == 0x9F)
            {
                Check(output.Length == 4, "three-byte identification response");
                byte[] identification = Convert.FromHexString(id);
                if (!matchingId) identification[1] ^= 1;
                identification.CopyTo(response, 1);
            }
            else
            {
                Check(output.Length == 2, "one-byte status response");
                response[1] = output[0] switch
                {
                    0x05 => status.Sr1,
                    0x35 => status.Sr2,
                    0x15 when registers == 3 => status.Sr3,
                    _ => throw new InvalidOperationException("Unexpected Fudan status command.")
                };
            }
            return Task.FromResult(response);
        }
    }
}
