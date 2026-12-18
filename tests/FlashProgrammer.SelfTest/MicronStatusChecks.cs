using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class MicronStatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        string[] models = ["N25Q256A13", "N25Q512A83", "MT25QL128AB", "MT25QL256A", "MT25QL512A", "MT25QL02GC"];
        int snapshots = 0;
        foreach (string model in models)
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(!profile.CanWriteProtection && profile.Registers.Count == 1 &&
                profile.Registers[0].ReadOpcode == 5 && profile.Registers[0].ReadOnlyMask == 0xFF &&
                profile.Registers[0].EditableMask == 0 && chip.StatusRegisters!.WriteCommands.Count == 0,
                model + " has read-only status transactions");
            Check(profile.ActualClockHz == 468750 && profile.ClockIndex == 7,
                model + " uses the conservative default status clock");
            for (int value = 0; value < 256; value++)
            {
                var bus = new Simulation(Convert.FromHexString(chip.IdText), (byte)value);
                var before = new NorStatusSnapshot((byte)value, 0, 0);
                Check(await NorStatusRegisters.ReadAsync(profile, bus) == before,
                    model + " preserves every status byte");
                Check(bus.Transfers == 2, "one ID read and one status read");
                await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(
                    profile, before, before with { Sr1 = (byte)(before.Sr1 ^ 4) }, true, bus));
                Check(bus.Transfers == 2 && bus.Writes == 0,
                    "status edits are rejected before another SPI transfer");
                snapshots++;
            }
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            var canceledBus = new Simulation(Convert.FromHexString(chip.IdText), 0);
            await ExpectAsync<OperationCanceledException>(() => NorStatusRegisters.ReadAsync(
                profile, canceledBus, canceled.Token));
            Check(canceledBus.Transfers == 0, "cancellation precedes status transfers");
        }
        Console.WriteLine($"PASS: six Micron selections, {snapshots} status snapshots, read-only transactions and cancellation");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Micron status check failed: " + message);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class Simulation(byte[] id, byte status) : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public int Transfers { get; private set; }
        public int Writes { get; private set; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Transfers++;
            if (kind == SpiTransferKind.Write)
            {
                Writes++;
                throw new InvalidOperationException("Unexpected Micron status write.");
            }
            Check(settings is { Clock: 7, Mode: 0, LsbFirst: false }, "standard SPI settings");
            Check(kind == SpiTransferKind.FullDuplex && inputLength == output.Length,
                "one full-duplex command frame");
            var response = new byte[inputLength];
            if (output[0] == 0x9F)
            {
                Check(output.Length == 4 && id.Length == 3, "three-byte catalog identification");
                id.CopyTo(response, 1);
            }
            else
            {
                Check(output.Length == 2 && output[0] == 5, "one-byte 05h status response");
                response[1] = status;
            }
            return Task.FromResult(response);
        }
    }
}
