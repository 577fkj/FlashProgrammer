using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class AtmelPendingStatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        (string Model, string Id, long Capacity, int Page)[] cases = [
            ("AT25DF041", "1F4400", 524288, 256),
            ("AT25F2048A", "1F63", 262144, 256),
            ("AT25F4096A", "1F64", 524288, 256),
            ("AT26DF081", "1F4500", 1048576, 256),
            ("AT26DF321A", "1F4700", 4194304, 256),
            ("AT25F004", "1F0000", 524288, 0)
        ];
        foreach (var item in cases)
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == item.Model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(chip.IdText == item.Id && chip.CapacityBytes == item.Capacity && chip.PageBytes == item.Page,
                "catalog identification and geometry remain unchanged");
            Check(chip.StatusRegisters!.WriteCommands.Count == 0 && !profile.CanWriteProtection,
                "status writes require an exact-model definition");
            Check(profile.Registers.Count == 1 && profile.Registers.All(x =>
                x.ReadOnlyMask == 0xFF && x.EditableMask == 0 && x.OneTimeMask == 0),
                "all imported status bits are read-only");
            var bus = new NoTransferBus();
            for (int value = 0; value < 256; value++)
            {
                var expected = new NorStatusSnapshot((byte)value, 0, 0);
                await ExpectRejectedAsync(() => NorStatusRegisters.WriteAsync(
                    profile, expected, expected with { Sr1 = (byte)(expected.Sr1 ^ 4) }, true, bus));
                await ExpectRejectedAsync(() => NorStatusRegisters.WriteAsync(
                    profile, expected, expected with { Sr1 = (byte)(expected.Sr1 ^ 0x80) }, true, bus));
                Check(bus.Transfers == 0, "status-edit rejection precedes every bus transfer");
            }
        }
        Console.WriteLine("PASS: 6 pending Atmel selections, 1536 status snapshots and write rejection before bus access");
    }

    private static async Task ExpectRejectedAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected status-edit rejection.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Pending Atmel status check failed: " + message);
    }

    private sealed class NoTransferBus : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public int Transfers { get; private set; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            Transfers++;
            throw new IOException("A rejected status edit must not access the bus.");
        }
    }
}
