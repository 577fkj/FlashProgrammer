using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class ZbitStatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == "ZB25LQ40");
        NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
        Check(chip.IdText == "5E6013" && profile.Registers.Count == 3 && !profile.CanWriteProtection,
            "original identification and three read-only registers");
        Check(profile.Registers.Select(x => x.ReadOpcode).SequenceEqual(new byte[] { 0x05, 0x35, 0x15 }) &&
            profile.Registers.All(x => x.ReadOnlyMask == 0xFF && x.EditableMask == 0 && x.OneTimeMask == 0),
            "one-byte status commands preserve every bit");
        Check(profile.ClockIndex == 7 && profile.ActualClockHz == 468750, "catalog status clock");
        for (int value = 0; value < 256; value++)
        {
            var expected = new NorStatusSnapshot((byte)value, (byte)(value ^ 0xFF), (byte)(value ^ 0xA5));
            var bus = new Simulation(expected);
            Check(await NorStatusRegisters.ReadAsync(profile, bus) == expected, "all three status bytes");
            Check(bus.Transfers == 4, "one identity read and three status reads");
            await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(
                profile, expected, expected with { Sr1 = (byte)(expected.Sr1 ^ 4) }, true, bus));
            Check(bus.Transfers == 4, "status changes are rejected before another transfer");
        }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var canceledBus = new Simulation(new NorStatusSnapshot(0, 0, 0));
        await ExpectAsync<OperationCanceledException>(() => NorStatusRegisters.ReadAsync(profile, canceledBus, canceled.Token));
        Check(canceledBus.Transfers == 0, "cancellation precedes transfers");
        var mismatchBus = new Simulation(new NorStatusSnapshot(0, 0, 0), matchingId: false);
        await ExpectAsync<IOException>(() => NorStatusRegisters.ReadAsync(profile, mismatchBus));
        Check(mismatchBus.Transfers == 1, "identity mismatch precedes status reads");
        Console.WriteLine("PASS: ZB25LQ40 original identification, 256 three-register status snapshots, read-only transactions and cancellation");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Zbit status check failed: " + message);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class Simulation(NorStatusSnapshot status, bool matchingId = true) : IProgrammerSpiDebugger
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
                new byte[] { 0x5E, matchingId ? (byte)0x60 : (byte)0x50, 0x13 }.CopyTo(response, 1);
            }
            else
            {
                Check(output.Length == 2, "one-byte status response");
                response[1] = output[0] switch
                {
                    0x05 => status.Sr1,
                    0x35 => status.Sr2,
                    0x15 => status.Sr3,
                    _ => throw new InvalidOperationException("Unexpected Zbit status command.")
                };
            }
            return Task.FromResult(response);
        }
    }
}
