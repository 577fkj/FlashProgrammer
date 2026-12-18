using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class GigaDeviceLf256StatusChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = CatalogChecks.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == "GD25LF256F");
        NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
        Check(chip.IdText == "C86319" && chip.CapacityBytes == 33554432 && chip.PageBytes == 256,
            "exact-model identification and geometry");
        Check(profile.Registers.Count == 3 && profile.Registers.Select(x => x.ReadOpcode)
            .SequenceEqual(new byte[] { 5, 0x35, 0x15 }), "three independent status reads");
        Check(chip.StatusRegisters!.WriteCommands.Count == 0 && !profile.CanWriteProtection &&
            profile.Registers.All(x => x.ReadOnlyMask == 0xFF && x.EditableMask == 0 && x.OneTimeMask == 0),
            "all status writes are disabled");
        Check(profile.EditorProtocol.Idle2Mask == 0x84 && profile.ActualClockHz == 468750 && profile.ClockIndex == 7,
            "suspension descriptors and standard SPI fallback clock");
        int snapshots = 0, rejectedEdits = 0;
        for (int register = 0; register < 3; register++)
        for (int value = 0; value < 256; value++)
        {
            var before = register switch
            {
                0 => new NorStatusSnapshot((byte)value, 2, 0x10),
                1 => new NorStatusSnapshot(0, (byte)value, 0x10),
                _ => new NorStatusSnapshot(0, 2, (byte)value)
            };
            var readBus = new ReadSimulation(chip, before);
            Check(await NorStatusRegisters.ReadAsync(profile, readBus) == before,
                "all raw register values are preserved");
            Check(readBus.Commands.SequenceEqual(new byte[] { 0x9F, 5, 0x35, 0x15 }),
                "status read emits only identification and three register reads");
            for (int bit = 0; bit < 8; bit++)
            {
                var desired = register switch
                {
                    0 => before with { Sr1 = (byte)(before.Sr1 ^ (1 << bit)) },
                    1 => before with { Sr2 = (byte)(before.Sr2 ^ (1 << bit)) },
                    _ => before with { Sr3 = (byte)(before.Sr3 ^ (1 << bit)) }
                };
                var rejectedBus = new NoTransferBus();
                await ExpectAsync<InvalidOperationException>(() =>
                    NorStatusRegisters.WriteAsync(profile, before, desired, true, rejectedBus));
                Check(rejectedBus.Transfers == 0, "every status edit is rejected before bus access");
                rejectedEdits++;
            }
            snapshots++;
        }
        var initial = new NorStatusSnapshot(0, 2, 0);
        var wrongId = new ReadSimulation(chip, initial) { WrongId = true };
        await ExpectAsync<IOException>(() => NorStatusRegisters.ReadAsync(profile, wrongId));
        Check(wrongId.Commands.SequenceEqual(new byte[] { 0x9F }), "incorrect ID prevents register reads");
        await ExpectAsync<IOException>(() => NorStatusRegisters.ReadAsync(profile,
            new ReadSimulation(chip, initial) { ShortResponse = true }));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledBus = new NoTransferBus();
        await ExpectAsync<OperationCanceledException>(() =>
            NorStatusRegisters.ReadAsync(profile, cancelledBus, cancelled.Token));
        Check(cancelledBus.Transfers == 0, "cancellation prevents bus access");
        Console.WriteLine($"PASS: GD25LF256F, {snapshots} raw three-register snapshots, {rejectedEdits} rejected status edits, identification, short responses and cancellation");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("GD25LF256F status check failed: " + message);
    }

    private sealed class ReadSimulation(ChipEntry chip, NorStatusSnapshot snapshot) : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public List<byte> Commands { get; } = [];
        public bool WrongId { get; init; }
        public bool ShortResponse { get; init; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(kind == SpiTransferKind.FullDuplex && inputLength == output.Length,
                "reads use full-duplex transactions");
            Check(settings is { Clock: 7, Mode: 0, LsbFirst: false }, "standard SPI settings");
            Check(output.Skip(1).All(x => x == 0xFF), "read filler bytes");
            Commands.Add(output[0]);
            if (ShortResponse) return Task.FromResult(new byte[inputLength - 1]);
            byte[] response = new byte[inputLength];
            if (output[0] == 0x9F)
            {
                Check(output.Length == 4, "three-byte identification response");
                (WrongId ? new byte[3] : Convert.FromHexString(chip.IdText)).CopyTo(response, 1);
            }
            else
            {
                Check(output.Length == 2, "single status byte response");
                response[1] = output[0] switch
                {
                    5 => snapshot.Sr1, 0x35 => snapshot.Sr2, 0x15 => snapshot.Sr3,
                    _ => throw new InvalidOperationException("Unexpected GD25LF256F read opcode.")
                };
            }
            return Task.FromResult(response);
        }
    }

    private sealed class NoTransferBus : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public int Transfers { get; private set; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            Transfers++;
            throw new IOException("Rejected operations must not access the bus.");
        }
    }
}
