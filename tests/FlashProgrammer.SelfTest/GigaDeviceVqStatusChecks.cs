using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class GigaDeviceVqStatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = Load();
        int snapshots = 0;
        foreach (string model in new[] { "GD25VQ21B", "GD25VQ41B" })
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(profile.ActualClockHz == 468750 && profile.ClockIndex == 7 &&
                profile.EditorProtocol.Strategy == "catalog-status-v1" && profile.EditorProtocol.WriteTimeoutMs == 1000,
                "documented status configuration");
            Check(profile.Registers.Count == 2 && profile.Registers[0].ReadOpcode == 5 &&
                profile.Registers[1].ReadOpcode == 0x35 && profile.Registers[0].EditableMask == 0x7C &&
                profile.Registers[1].EditableMask == 0 && profile.EditorProtocol.Idle2Mask == 0x80,
                "BP permissions and SUS idle requirement");
            foreach (int sr2 in Enumerable.Range(0, 256).Where(x => (x & 0x81) == 0))
            {
                var before = new NorStatusSnapshot(0, (byte)sr2, 0);
                var desired = before with { Sr1 = 4 };
                var bus = new Simulation(chip, before);
                Check(await NorStatusRegisters.WriteAsync(profile, before, desired, true, bus) == desired &&
                    bus.EnableCount == 1 && bus.Writes.Count == 1 &&
                    bus.Writes.Single().SequenceEqual(new byte[] { 1, 4, (byte)sr2 }),
                    "one paired WRSR preserves QE, HPF, OTP locks and CMP");
                Check(bus.ReadOpcodes.All(x => x is 5 or 0x35 or 0x9F), "exact register and ID read commands");
                snapshots++;
            }
            var initial = new NorStatusSnapshot(0, 2, 0);
            var unchanged = new Simulation(chip, initial);
            Check(await NorStatusRegisters.WriteAsync(profile, initial, initial, true, unchanged) == initial &&
                unchanged.EnableCount == 0 && unchanged.Writes.Count == 0, "unchanged snapshot performs no write");
            foreach (int register in new[] { 0, 1 })
            for (int bit = 0; bit < 8; bit++)
            {
                if ((profile.Registers[register].EditableMask & (1 << bit)) != 0) continue;
                var desired = register == 0 ? initial with { Sr1 = (byte)(initial.Sr1 ^ (1 << bit)) }
                    : initial with { Sr2 = (byte)(initial.Sr2 ^ (1 << bit)) };
                var bus = new Simulation(chip, initial);
                await ExpectAsync<InvalidOperationException>(() =>
                    NorStatusRegisters.WriteAsync(profile, initial, desired, true, bus));
                Check(bus.EnableCount == 0 && bus.Writes.Count == 0 && bus.ReadOpcodes.Count == 0,
                    "SRP, non-protection and OTP changes precede no transfers");
            }
            foreach (byte mask in new byte[] { 1, 2, 3 })
            {
                var before = initial with { Sr1 = mask };
                var bus = new Simulation(chip, before);
                await ExpectAsync<InvalidOperationException>(() =>
                    NorStatusRegisters.WriteAsync(profile, before, before with { Sr1 = (byte)(mask | 4) }, true, bus));
                Check(bus.EnableCount == 0 && bus.Writes.Count == 0, "WIP or WEL prevents writes");
            }
            var suspended = initial with { Sr2 = 0x82 };
            var suspendedBus = new Simulation(chip, suspended);
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, suspended, suspended with { Sr1 = 4 }, true, suspendedBus));
            Check(suspendedBus.EnableCount == 0 && suspendedBus.Writes.Count == 0, "SUS prevents WREN and WRSR");
            var locked = initial with { Sr2 = 3 };
            var lockedBus = new Simulation(chip, locked) { IgnoreWrite = true };
            await ExpectAsync<NorStatusWriteException>(() =>
                NorStatusRegisters.WriteAsync(profile, locked, locked with { Sr1 = 4 }, true, lockedBus));
            Check(lockedBus.EnableCount == 1 && lockedBus.Writes.Count == 1,
                "an ignored status write is detected without retry");
            var changedBus = new Simulation(chip, initial with { Sr2 = 0 });
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, initial, initial with { Sr1 = 4 }, true, changedBus));
            Check(changedBus.EnableCount == 0 && changedBus.Writes.Count == 0, "changed snapshot prevents writes");
        }
        Console.WriteLine($"PASS: two GigaDevice VQ B models, {snapshots} preserved SR2 snapshots, paired writes, permissions and suspension checks");
    }

    private static ChipCatalog Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "chips.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        try
        {
            var lengths = (Dictionary<string, int>)typeof(ChipCatalog).Assembly
                .GetType("FlashProgrammer.Chips.CatalogValidator")!
                .GetMethod("Validate", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [document.RootElement])!;
            return (ChipCatalog)typeof(ChipCatalog).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single().Invoke([path, string.Empty, document.RootElement, lengths]);
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("GigaDevice VQ status check failed: " + message);
    }

    private sealed class Simulation(ChipEntry chip, NorStatusSnapshot initial) : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public NorStatusSnapshot Snapshot { get; private set; } = initial;
        public List<byte[]> Writes { get; } = [];
        public List<byte> ReadOpcodes { get; } = [];
        public int EnableCount { get; private set; }
        public bool IgnoreWrite { get; init; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(settings is { Clock: 7, Mode: 0, LsbFirst: false }, "selected standard SPI settings");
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
                    Check(output.Length == 3 && output[0] == 1 && (Snapshot.Sr1 & 3) == 2,
                        "WRSR follows WREN with exactly two status bytes");
                    Writes.Add(output.ToArray());
                    Snapshot = IgnoreWrite ? Snapshot with { Sr1 = (byte)(Snapshot.Sr1 & ~2) }
                        : new(output[1], output[2], 0);
                }
                return Task.FromResult(Array.Empty<byte>());
            }
            Check(kind == SpiTransferKind.FullDuplex && inputLength == output.Length, "one complete read frame");
            ReadOpcodes.Add(output[0]);
            byte[] response = new byte[inputLength];
            if (output[0] == 0x9F)
                Convert.FromHexString(chip.IdText).CopyTo(response, 1);
            else response[1] = output[0] switch
            {
                5 => Snapshot.Sr1, 0x35 => Snapshot.Sr2,
                _ => throw new InvalidOperationException("Unexpected GigaDevice VQ read opcode.")
            };
            return Task.FromResult(response);
        }
    }
}
