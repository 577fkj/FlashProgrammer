using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class WinbondStatusChecks
{
    private static readonly string[] Models = [
        "W25Q64BV", "W25Q64CV", "W25Q64FV", "W25Q80BV", "W25Q80DV",
        "W25Q80BV/W25Q80DV"
    ];

    public static async Task RunAsync()
    {
        ChipCatalog catalog = Load();
        int snapshots = 0;
        foreach (string model in Models)
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(profile.Registers.Count == 2 && profile.Registers[0].ReadOpcode == 5 &&
                profile.Registers[1].ReadOpcode == 0x35 && profile.ActualClockHz == 468750 &&
                profile.EditorProtocol.WriteTimeoutMs == 1000,
                model + " selects two documented status registers");
            Check(profile.Registers[0].EditableMask == 0x1C &&
                profile.Registers[1].EditableMask == (model == "W25Q64BV" ? 0 : 0x40),
                model + " permits only catalog protection fields");
            IEnumerable<int> values = model == "W25Q64BV" ? [0, 2] : Enumerable.Range(0, 128).Where(x => (x & 1) == 0);
            foreach (int sr2 in values)
            {
                var before = new NorStatusSnapshot(0x60, (byte)sr2, 0);
                var desired = before with { Sr1 = 0x64 };
                var bus = new Simulation(chip, before);
                Check(await NorStatusRegisters.WriteAsync(profile, before, desired, true, bus) == desired &&
                    bus.EnableCount == 1 && bus.Writes.Count == 1 &&
                    bus.Writes[0].SequenceEqual(new byte[] { 1, 0x64, (byte)sr2 }),
                    model + " preserves SR2 in one two-data-byte WRSR transaction");
                Check(bus.ReadOpcodes.All(x => x is 5 or 0x35 or 0x9F),
                    model + " reads only documented status and identification commands");
                snapshots++;
                if (profile.Registers[1].EditableMask != 0)
                {
                    desired = before with { Sr2 = (byte)(before.Sr2 ^ 0x40) };
                    bus = new Simulation(chip, before);
                    Check(await NorStatusRegisters.WriteAsync(profile, before, desired, true, bus) == desired &&
                        bus.Writes.Single().SequenceEqual(new byte[] { 1, before.Sr1, desired.Sr2 }),
                        model + " preserves SR1 and OTP bits when changing CMP");
                }
            }
            var initial = new NorStatusSnapshot(0x60, 2, 0);
            var unchanged = new Simulation(chip, initial);
            Check(await NorStatusRegisters.WriteAsync(profile, initial, initial, true, unchanged) == initial &&
                unchanged.EnableCount == 0 && unchanged.Writes.Count == 0,
                "unchanged status performs no write");
            for (int register = 0; register < 2; register++)
            for (int bit = 0; bit < 8; bit++)
            {
                if ((profile.Registers[register].EditableMask & (1 << bit)) != 0) continue;
                var desired = register == 0 ? initial with { Sr1 = (byte)(initial.Sr1 ^ (1 << bit)) }
                    : initial with { Sr2 = (byte)(initial.Sr2 ^ (1 << bit)) };
                var bus = new Simulation(chip, initial);
                await ExpectAsync<InvalidOperationException>(() =>
                    NorStatusRegisters.WriteAsync(profile, initial, desired, true, bus));
                Check(bus.EnableCount == 0 && bus.Writes.Count == 0 && bus.ReadOpcodes.Count == 0,
                    "reserved, OTP and non-protection edits are rejected before transfers");
            }
            if (model != "W25Q64BV")
            {
                Check(profile.EditorProtocol.Idle2Mask == 0x80, "SUS must be clear before status writes");
                var suspended = initial with { Sr2 = 0x82 };
                var bus = new Simulation(chip, suspended);
                await ExpectAsync<InvalidOperationException>(() =>
                    NorStatusRegisters.WriteAsync(profile, suspended, suspended with { Sr1 = 0x64 }, true, bus));
                Check(bus.EnableCount == 0 && bus.Writes.Count == 0, "suspension prevents WREN and WRSR");
            }
            foreach (byte mask in new byte[] { 1, 2, 3 })
            {
                var busy = initial with { Sr1 = (byte)(initial.Sr1 | mask) };
                var bus = new Simulation(chip, busy);
                await ExpectAsync<InvalidOperationException>(() =>
                    NorStatusRegisters.WriteAsync(profile, busy, busy with { Sr1 = (byte)(busy.Sr1 | 4) }, true, bus));
                Check(bus.EnableCount == 0 && bus.Writes.Count == 0, "BUSY or WEL prevents status edits");
            }
            var changed = new Simulation(chip, initial with { Sr2 = 0 });
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, initial, initial with { Sr1 = 0x64 }, true, changed));
            Check(changed.EnableCount == 0 && changed.Writes.Count == 0, "changed snapshots prevent writes");
            var unconfirmed = new Simulation(chip, initial);
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, initial, initial with { Sr1 = 0x64 }, false, unconfirmed));
            Check(unconfirmed.ReadOpcodes.Count == 0, "confirmation precedes status transfers");
        }
        ChipEntry merged = catalog.SelectableChips.Single(x => x.Model == "W25Q64BV/W25Q64CV/W25Q64FV");
        try
        {
            NorStatusProfile.FromCatalog(catalog, merged);
            throw new InvalidOperationException("Accepted a datasheet-only merged status definition.");
        }
        catch (NotSupportedException) { }
        await W25Q80ProgramChecks.RunAsync(catalog);
        Console.WriteLine($"PASS: six Winbond selections, {snapshots} preserved SR2 snapshots, paired writes, permissions and idle-state checks");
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
        if (!condition) throw new InvalidOperationException("Winbond status check failed: " + message);
    }

    private sealed class Simulation(ChipEntry chip, NorStatusSnapshot initial) : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public NorStatusSnapshot Snapshot { get; private set; } = initial;
        public List<byte[]> Writes { get; } = [];
        public List<byte> ReadOpcodes { get; } = [];
        public int EnableCount { get; private set; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(settings is { Clock: 7, Mode: 0, LsbFirst: false }, "documented standard SPI settings");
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
                    Check(output.Length == 3 && output[0] == 1 && (Snapshot.Sr1 & 3) == 2,
                        "WRSR requires WREN and exactly two data bytes");
                    Writes.Add(output.ToArray());
                    Snapshot = new(output[1], output[2], 0);
                }
                return Task.FromResult(Array.Empty<byte>());
            }
            Check(kind == SpiTransferKind.FullDuplex && inputLength == output.Length,
                "one chip-select frame for command and response");
            ReadOpcodes.Add(output[0]);
            byte[] response = new byte[inputLength];
            if (output[0] == 0x9F)
                Convert.FromHexString(chip.IdText.Split(" / ", StringSplitOptions.None)[0]).CopyTo(response, 1);
            else response[1] = output[0] switch
            {
                5 => Snapshot.Sr1, 0x35 => Snapshot.Sr2,
                _ => throw new InvalidOperationException("Unexpected Winbond status opcode.")
            };
            return Task.FromResult(response);
        }
    }
}
