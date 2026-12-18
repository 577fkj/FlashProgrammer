using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class GigaDeviceUnresolvedStatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        (string Model, string Id, long Capacity, int Page)[] cases = [
            ("GD25F256F", "C84319", 33554432, 256),
            ("GD55LT512WE", "C8661A", 67108864, 256)
        ];
        foreach (var item in cases)
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == item.Model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(chip.IdText == item.Id && chip.CapacityBytes == item.Capacity && chip.PageBytes == item.Page,
                "catalog identification and geometry remain unchanged");
            Check(chip.StatusRegisters!.WriteCommands.Count == 0 && !profile.CanWriteProtection,
                "status writes require an exact-model definition");
            Check(profile.Registers.Count == 2 && profile.Registers.All(x =>
                x.ReadOnlyMask == 0xFF && x.EditableMask == 0 && x.OneTimeMask == 0),
                "all imported status bits are read-only");
            var bus = new NoTransferBus();
            for (int value = 0; value < 256; value++)
            {
                var expected = new NorStatusSnapshot((byte)value, (byte)value, 0);
                await ExpectRejectedAsync(() => NorStatusRegisters.WriteAsync(
                    profile, expected, expected with { Sr1 = (byte)(expected.Sr1 ^ 4) }, true, bus));
                await ExpectRejectedAsync(() => NorStatusRegisters.WriteAsync(
                    profile, expected, expected with { Sr2 = (byte)(expected.Sr2 ^ 1) }, true, bus));
                Check(bus.Transfers == 0, "status-edit rejection precedes every bus transfer");
            }
        }
        Console.WriteLine("PASS: 2 unresolved GigaDevice selections, 512 paired status snapshots and write rejection before bus access");
    }

    private static async Task ExpectRejectedAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected status-edit rejection.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Unresolved GigaDevice status check failed: " + message);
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
