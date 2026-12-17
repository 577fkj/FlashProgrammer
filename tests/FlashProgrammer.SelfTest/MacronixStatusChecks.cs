using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class MacronixStatusChecks
{
    private static readonly string[] Models = [
        "MX25L3233F", "MX25L3235E", "MX25L3239E", "MX25L3273E",
        "MX25L3275E", "MX25L6435E", "MX25L6439E", "MX25L6473E",
        "MX25L6473F", "MX25L6475E"
    ];

    public static async Task RunAsync()
    {
        ChipCatalog catalog = Load();
        foreach (string model in Models)
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(profile.ActualClockHz == 468750 && profile.ClockIndex == 7 &&
                profile.CanWriteProtection && profile.EditorProtocol.WriteTimeoutMs == 1000 &&
                profile.EditorProtocol.Strategy == "catalog-status-v1",
                model + " selects the documented status protocol");
            Check(profile.Registers[0].EditableMask == 0x3C &&
                profile.Registers.Skip(1).All(x => x.EditableMask == 0 && x.ReadOnlyMask == 0xFF),
                model + " permits only BP0-BP3 edits");
            for (int configuration = 0; configuration < 256; configuration++)
            {
                var before = new NorStatusSnapshot(0x40, (byte)configuration,
                    profile.Registers.Count == 3 ? (byte)3 : (byte)0);
                var desired = before with { Sr1 = 0x44 };
                var bus = new Simulation(chip, before);
                NorStatusSnapshot after = await NorStatusRegisters.WriteAsync(profile, before, desired, true, bus);
                Check(after == desired && bus.Writes.Count == 1 &&
                    bus.Writes[0].SequenceEqual(new byte[] { 1, 0x44, (byte)configuration }) &&
                    bus.Snapshot.Sr3 == before.Sr3 && bus.EnableCount == 1 &&
                    bus.ReadOpcodes.Contains((byte)0x15) &&
                    (profile.Registers.Count != 3 || bus.ReadOpcodes.Contains((byte)0x2B)),
                    model + " preserves every CR value and the security register in a three-byte command frame");
            }
            var initial = new NorStatusSnapshot(0x40, 0x88, profile.Registers.Count == 3 ? (byte)3 : (byte)0);
            var untouched = new Simulation(chip, initial);
            Check(await NorStatusRegisters.WriteAsync(profile, initial, initial, true, untouched) == initial &&
                untouched.EnableCount == 0 && untouched.Writes.Count == 0,
                "unchanged snapshots do not issue WREN or WRSR");
            foreach (int bit in new[] { 0, 1, 6, 7 })
                await RejectEditAsync(profile, chip, initial, initial with { Sr1 = (byte)(initial.Sr1 ^ (1 << bit)) });
            for (int bit = 0; bit < 8; bit++)
            {
                await RejectEditAsync(profile, chip, initial, initial with { Sr2 = (byte)(initial.Sr2 ^ (1 << bit)) });
                if (profile.Registers.Count == 3)
                    await RejectEditAsync(profile, chip, initial, initial with { Sr3 = (byte)(initial.Sr3 ^ (1 << bit)) });
            }
            var changed = new Simulation(chip, initial with { Sr2 = 0 });
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, initial, initial with { Sr1 = 0x44 }, true, changed));
            Check(changed.Writes.Count == 0 && changed.EnableCount == 0,
                "a changed CR snapshot prevents status writes");
            var unconfirmed = new Simulation(chip, initial);
            await ExpectAsync<InvalidOperationException>(() =>
                NorStatusRegisters.WriteAsync(profile, initial, initial with { Sr1 = 0x44 }, false, unconfirmed));
            Check(unconfirmed.ReadOpcodes.Count == 0 && unconfirmed.Writes.Count == 0,
                "confirmation precedes all status transactions");
        }
        await CheckFailuresAsync(catalog);
        await CheckSuspendedAsync(catalog);
        Console.WriteLine("PASS: 10 Macronix models, 256 CR values each, combined status writes, permissions, polling, cancellation and suspended-state checks");
    }

    private static async Task RejectEditAsync(NorStatusProfile profile, ChipEntry chip,
        NorStatusSnapshot before, NorStatusSnapshot desired)
    {
        var bus = new Simulation(chip, before);
        await ExpectAsync<InvalidOperationException>(() =>
            NorStatusRegisters.WriteAsync(profile, before, desired, true, bus));
        Check(bus.EnableCount == 0 && bus.Writes.Count == 0 && bus.ReadOpcodes.Count == 0,
            "read-only fields cannot be changed");
    }

    private static async Task CheckSuspendedAsync(ChipCatalog catalog)
    {
        foreach (string model in new[] { "MX25L3239E", "MX25L6439E" })
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == model);
            NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
            Check(profile.EditorProtocol.Idle3Mask == 0x0C, "PSB and ESB are required to be zero");
            foreach (byte mask in new byte[] { 4, 8, 12 })
            {
                var before = new NorStatusSnapshot(0x40, 0x88, mask);
                var bus = new Simulation(chip, before);
                await ExpectAsync<InvalidOperationException>(() =>
                    NorStatusRegisters.WriteAsync(profile, before, before with { Sr1 = 0x44 }, true, bus));
                Check(bus.EnableCount == 0 && bus.Writes.Count == 0,
                    model + " rejects status changes during program or erase suspension");
            }
        }
    }

    private static async Task CheckFailuresAsync(ChipCatalog catalog)
    {
        ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == "MX25L3233F");
        NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
        var before = new NorStatusSnapshot(0x40, 0x88, 0);
        var desired = before with { Sr1 = 0x44 };
        var wrongId = new Simulation(chip, before) { WrongId = true };
        await ExpectAsync<IOException>(() => NorStatusRegisters.WriteAsync(profile, before, desired, true, wrongId));
        Check(wrongId.Writes.Count == 0 && wrongId.EnableCount == 0, "target identity precedes WREN");
        var shortRead = new Simulation(chip, before) { ShortRead = true };
        await ExpectAsync<IOException>(() => NorStatusRegisters.WriteAsync(profile, before, desired, true, shortRead));
        var noEnable = new Simulation(chip, before) { IgnoreEnable = true };
        NorStatusWriteException enableError = await ExpectAsync<NorStatusWriteException>(() =>
            NorStatusRegisters.WriteAsync(profile, before, desired, true, noEnable));
        Check(!enableError.RegistersMayHaveChanged && noEnable.Writes.Count == 0 &&
            noEnable.EnableCount == 1, "failed WREN prevents WRSR");
        var failed = new Simulation(chip, before) { FailWrite = true };
        NorStatusWriteException writeError = await ExpectAsync<NorStatusWriteException>(() =>
            NorStatusRegisters.WriteAsync(profile, before, desired, true, failed));
        Check(writeError.RegistersMayHaveChanged && failed.Writes.Count == 1,
            "a transfer failure records one write attempt");
        var ignored = new Simulation(chip, before) { IgnoreWrite = true };
        NorStatusWriteException mismatch = await ExpectAsync<NorStatusWriteException>(() =>
            NorStatusRegisters.WriteAsync(profile, before, desired, true, ignored));
        Check(mismatch.RegistersMayHaveChanged && ignored.Writes.Count == 1,
            "readback mismatch does not repeat the write");
        var busy = new Simulation(chip, before) { StayBusy = true };
        NorStatusWriteException timeout = await ExpectAsync<NorStatusWriteException>(() =>
            NorStatusRegisters.WriteAsync(profile, before, desired, true, busy));
        Check(timeout.InnerException is TimeoutException && busy.Writes.Count == 1,
            "WIP polling stops at the selected timeout");
        using var cancellation = new CancellationTokenSource();
        var cancelled = new Simulation(chip, before) { AfterWrite = cancellation.Cancel };
        NorStatusWriteCanceledException cancelledError = await ExpectAsync<NorStatusWriteCanceledException>(() =>
            NorStatusRegisters.WriteAsync(profile, before, desired, true, cancelled, cancellation.Token));
        Check(cancelledError.RegistersMayHaveChanged && cancelled.Writes.Count == 1,
            "cancellation after WRSR reports the attempted modification");
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var untouched = new Simulation(chip, before);
        await ExpectAsync<OperationCanceledException>(() =>
            NorStatusRegisters.WriteAsync(profile, before, desired, true, untouched, preCancelled.Token));
        Check(untouched.ReadOpcodes.Count == 0 && untouched.Writes.Count == 0,
            "a pre-cancelled operation performs no transfers");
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

    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Macronix status check failed: " + message);
    }

    private sealed class Simulation(ChipEntry chip, NorStatusSnapshot initial) : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public NorStatusSnapshot Snapshot { get; private set; } = initial;
        public List<byte[]> Writes { get; } = [];
        public List<byte> ReadOpcodes { get; } = [];
        public int EnableCount { get; private set; }
        public bool WrongId { get; init; }
        public bool ShortRead { get; init; }
        public bool IgnoreEnable { get; init; }
        public bool FailWrite { get; init; }
        public bool IgnoreWrite { get; init; }
        public bool StayBusy { get; init; }
        public Action? AfterWrite { get; init; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(settings is { Clock: 7, Mode: 0, LsbFirst: false }, "selected SPI configuration");
            if (kind == SpiTransferKind.Write)
            {
                Check(inputLength == 0, "write transfers have no response bytes");
                if (output.SequenceEqual(new byte[] { 6 }))
                {
                    EnableCount++;
                    if (!IgnoreEnable) Snapshot = Snapshot with { Sr1 = (byte)(Snapshot.Sr1 | 2) };
                }
                else
                {
                    Check(output.Length == 3 && output[0] == 1 && (Snapshot.Sr1 & 3) == 2,
                        "WRSR follows WREN and supplies exactly SR1 and CR");
                    Writes.Add(output.ToArray());
                    if (FailWrite) throw new IOException("Simulated write transfer failure.");
                    Snapshot = Snapshot with { Sr1 = (byte)(Snapshot.Sr1 & ~2) };
                    if (!IgnoreWrite) Snapshot = Snapshot with { Sr1 = output[1], Sr2 = output[2] };
                    if (StayBusy) Snapshot = Snapshot with { Sr1 = (byte)(Snapshot.Sr1 | 1) };
                    AfterWrite?.Invoke();
                }
                return Task.FromResult(Array.Empty<byte>());
            }
            Check(kind == SpiTransferKind.FullDuplex && inputLength == output.Length,
                "register reads use full-duplex frames");
            ReadOpcodes.Add(output[0]);
            if (ShortRead) return Task.FromResult(Array.Empty<byte>());
            byte[] response = new byte[inputLength];
            if (output[0] == 0x9F)
            {
                byte[] signature = Convert.FromHexString(chip.IdText.Split(" / ", StringSplitOptions.None)[0]);
                if (WrongId) signature[0] ^= 0xFF;
                signature.CopyTo(response, 1);
            }
            else response[1] = output[0] switch
            {
                5 => Snapshot.Sr1, 0x15 => Snapshot.Sr2, 0x2B => Snapshot.Sr3,
                _ => throw new InvalidOperationException("Unexpected status command.")
            };
            return Task.FromResult(response);
        }
    }
}
