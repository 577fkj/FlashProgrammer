using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class PendingSerialStatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        (string Model, string Id, long Capacity, int Registers)[] cases = [
            ("W25R256JW", "EF6019", 33554432, 3),
            ("GD25LF512MF", "C8631A", 67108864, 2),
            ("A25L80PT", "372024", 1048576, 1),
            ("A25L80PU", "372014", 1048576, 1),
            ("EN25F64", "1C3117", 8388608, 1)
        ];
        int snapshots = 0, edits = 0;
        foreach (var item in cases)
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == item.Model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(chip.IdText == item.Id && chip.CapacityBytes == item.Capacity && chip.PageBytes == 256,
                "catalog identification and geometry remain unchanged");
            Check(profile.Registers.Count == item.Registers && !profile.CanWriteProtection &&
                chip.StatusRegisters!.WriteCommands.Count == 0 && profile.Registers.All(x =>
                    x.ReadOnlyMask == 0xFF && x.EditableMask == 0 && x.OneTimeMask == 0),
                "imported registers are read-only");
            var bus = new NoTransferBus();
            for (int register = 0; register < item.Registers; register++)
            for (int value = 0; value < 256; value++)
            {
                var before = new NorStatusSnapshot((byte)value, (byte)value, (byte)value);
                for (int bit = 0; bit < 8; bit++)
                {
                    var desired = register switch
                    {
                        0 => before with { Sr1 = (byte)(before.Sr1 ^ (1 << bit)) },
                        1 => before with { Sr2 = (byte)(before.Sr2 ^ (1 << bit)) },
                        _ => before with { Sr3 = (byte)(before.Sr3 ^ (1 << bit)) }
                    };
                    await ExpectRejectedAsync(() => NorStatusRegisters.WriteAsync(profile, before, desired, true, bus));
                    Check(bus.Transfers == 0, "every edit is rejected before bus access");
                    edits++;
                }
                snapshots++;
            }
        }
        Console.WriteLine($"PASS: {cases.Length} pending serial selections, {snapshots} register snapshots and {edits} rejected edits before bus access");
    }

    private static async Task ExpectRejectedAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected status-edit rejection.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Pending serial status check failed: " + message);
    }

    private sealed class NoTransferBus : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public int Transfers { get; private set; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            Transfers++;
            throw new IOException("Rejected status edits must not access the bus.");
        }
    }
}
