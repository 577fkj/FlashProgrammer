using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class I2cSpdChecks
{
    public static async Task RunAsync()
    {
        ChipCatalog catalog = Load();
        foreach (string model in new[] { "S-34C02B", "S-34C04A" })
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == model);
            bool paged = model == "S-34C04A";
            int capacity = paged ? 512 : 256;
            var reader = I2cEepromReadProfile.FromCatalog(catalog, chip);
            var programmer = I2cEepromProgramProfile.FromCatalog(catalog, chip);
            Check(chip.Bus == "I2C_SPD" && chip.WritesAllowed && !chip.CanClearSpdProtection &&
                chip.I2cOptions is { ByteReadWrite: true, Address: true, Protection: null } &&
                reader.WordAddressBytes == 1 && reader.WordAddressBits == 8 &&
                reader.PinAddressBits == 3 && reader.BankAddressBits == 0 &&
                reader.BankWindowBytes == 256 && reader.Speed == I2cSpeed.KHz100 &&
                programmer.PageBytes == 16 && programmer.WriteCycleTimeoutMs == 10,
                model + " exposes only validated memory operations");
            Check((reader.PageSelectStrategy == "spd-256") == paged, "page selection is model-specific");
            for (byte pins = 0; pins < 8; pins++)
                for (int address = 0; address < capacity; address++)
                    Check(reader.GetDeviceAddress(address, pins) == 0x50 + pins &&
                        reader.BuildWordAddress(address).SequenceEqual(new byte[] { (byte)address }),
                        "all memory addresses retain their device-address pins");
            var selected = I2cEepromReadProfile.FromCatalog(catalog, chip, deviceAddress7Bit: 0x57);
            Check(selected.GetAddressPins(0x57) == 7, "explicit device-address selection retains all three pins");
            Expect<ArgumentOutOfRangeException>(() => reader.GetDeviceAddress(capacity, 0));
            Expect<ArgumentOutOfRangeException>(() => reader.GetDeviceAddress(0, 8));
            Expect<ArgumentOutOfRangeException>(() => reader.GetAddressPins(0x58));
            var bus = new Simulation(capacity);
            using var output = new MemoryStream();
            await I2cEepromReader.ReadAsync(reader, 7, 0, capacity, output, bus);
            Check(output.ToArray().SequenceEqual(bus.Memory) && bus.Reads.Count == (paged ? 4 : 2) &&
                bus.Reads.All(x => x.Device == 0x57 && x.Word == 0 && x.Length == 256) &&
                bus.Reads.Select(x => x.Page).SequenceEqual(paged ? new[] { 0, 0, 1, 1 } : new[] { 0, 0 }),
                "full-memory reads split at each 256-byte window");
            Check(bus.Selections.SequenceEqual(paged ? new byte[] { 0x36, 0x36, 0x37, 0x37, 0x36 } : []),
                "each read sample selects its page and the operation ends on page zero");

            byte[] bytes = Enumerable.Range(0, paged ? 20 : 7).Select(x => (byte)(0x91 + x)).ToArray();
            using var image = new MemoryStream(bytes, writable: false);
            await I2cEepromProgrammer.ProgramAsync(programmer, 5, 249, image, 0, bytes.Length, bus, bus);
            Check(bus.Memory.AsSpan(249, bytes.Length).SequenceEqual(bytes) &&
                bus.Writes.Select(x => (x.Device, x.Word, x.Data.Length, x.Page)).SequenceEqual(
                    paged ? new[] { ((byte)0x55, (byte)249, 7, 0), ((byte)0x55, (byte)0, 13, 1) }
                          : new[] { ((byte)0x55, (byte)249, 7, 0) }) &&
                bus.Polls.All(x => x == 0x55) && bus.Page == 0,
                "unaligned programming respects physical pages, selected windows and ACK polling");
            var byteReader = I2cEepromReadProfile.FromCatalog(catalog, chip, byteReadWrite: true);
            using var oneByteOutput = new MemoryStream();
            var byteBus = new Simulation(capacity);
            await I2cEepromReader.ReadAsync(byteReader, 0, 254, paged ? 4 : 2, oneByteOutput, byteBus);
            Check(byteBus.Reads.All(x => x.Length == 1) && byteBus.Page == 0,
                "byte transfers retain page selection across the window boundary");
        }
        CheckValidation();
        await CheckFailuresAsync(catalog);
        Console.WriteLine("PASS: SPD memory profiles, all addresses and pins, page commands, bounded transfers, polling, readback and cleanup");
    }

    private static void CheckValidation()
    {
        foreach (var item in new[] { ("wordAddressBytes", 2), ("wordAddressBits", 9),
            ("bankAddressBits", 1), ("pinAddressBits", 2), ("baseAddress7Bit", 81) })
            Expect<InvalidDataException>(() => Load(root => Paged(root)["i2cRead"]![item.Item1] = item.Item2));
        Expect<InvalidDataException>(() => Load(root => Paged(root)["bus"] = "I2C_EEPROM"));
        Expect<InvalidDataException>(() => Load(root => Paged(root)["i2cRead"]!["pageSelectStrategy"] = "other"));
        Expect<InvalidDataException>(() => Load(root => Paged(root)["i2cRead"]!.AsObject().Remove("pageSelectStrategy")));
        Expect<InvalidDataException>(() => Load(root => Paged(root)["i2cRead"]!["controlByteAddressBits"] = 7));
        Expect<InvalidDataException>(() => Load(root => Paged(root)["geometry"]!["capacityBytes"] = 256));
        Expect<InvalidDataException>(() => Load(root => Paged(root)["geometry"]!["pageBytes"] = 8));
        Expect<InvalidDataException>(() => Load(root => Paged(root)["features"]!["i2c"]!["protection"] = "spd-reversible"));
        Expect<InvalidDataException>(() => Load(root => Ordinary(root)["i2cRead"]!["pageSelectStrategy"] = "spd-256"));
        ChipCatalog catalog = Load();
        ChipEntry unsupported = catalog.SelectableChips.Single(x => x.Model == "AT34C02");
        Expect<NotSupportedException>(() => I2cEepromReadProfile.FromCatalog(catalog, unsupported));
    }

    private static async Task CheckFailuresAsync(ChipCatalog catalog)
    {
        ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == "S-34C04A");
        var reader = I2cEepromReadProfile.FromCatalog(catalog, chip);
        var programmer = I2cEepromProgramProfile.FromCatalog(catalog, chip);
        var recovered = new Simulation(512) { ReadFailuresRemaining = 1 };
        using var recoveredOutput = new MemoryStream();
        await I2cEepromReader.ReadAsync(reader, 0, 256, 8, recoveredOutput, recovered);
        Check(recovered.Reads.Count == 3 && recovered.Selections.SequenceEqual(
            new byte[] { 0x37, 0x37, 0x37, 0x36 }) && recovered.Page == 0,
            "read retries reselect the requested window");
        var failed = new Simulation(512) { ReadFailuresRemaining = 10 };
        using var failedOutput = new MemoryStream();
        var readError = await ExpectAsync<I2cEepromReadException>(() =>
            I2cEepromReader.ReadAsync(reader, 0, 256, 8, failedOutput, failed));
        Check(readError.BytesWritten == 0 && readError.OperationAddress == 256 &&
            failed.Reads.Count == 4 && failed.Page == 0, "failed reads preserve their exact partial range");
        var cleanup = new Simulation(512) { FailPageZeroSelection = true };
        using var cleanupOutput = new MemoryStream();
        var cleanupError = await ExpectAsync<I2cEepromReadException>(() =>
            I2cEepromReader.ReadAsync(reader, 0, 256, 8, cleanupOutput, cleanup));
        Check(cleanupError.BytesWritten == 8 && cleanupError.OperationAddress == 256 &&
            cleanupOutput.Length == 8, "cleanup failure is reported after the complete received range");
        var combined = new Simulation(512) { ReadFailuresRemaining = 10, FailPageZeroSelection = true };
        var combinedError = await ExpectAsync<I2cEepromReadException>(() =>
            I2cEepromReader.ReadAsync(reader, 0, 256, 8, failedOutput, combined));
        Check(combinedError.InnerException is AggregateException { InnerExceptions.Count: 2 },
            "transfer and cleanup failures are both retained");
        using var canceled = new CancellationTokenSource();
        var cancelBus = new Simulation(512) { AfterRead = () => canceled.Cancel() };
        await ExpectAsync<I2cEepromReadCanceledException>(() =>
            I2cEepromReader.ReadAsync(reader, 0, 256, 8, failedOutput, cancelBus, token: canceled.Token));
        Check(cancelBus.Page == 0 && cancelBus.Selections.SequenceEqual(new byte[] { 0x37, 0x36 }),
            "cancellation still selects page zero");
        var idle = new Simulation(512);
        await ExpectAsync<OperationCanceledException>(() =>
            I2cEepromReader.ReadAsync(reader, 0, 0, 8, failedOutput, idle, token: canceled.Token));
        await ExpectAsync<ArgumentOutOfRangeException>(() =>
            I2cEepromReader.ReadAsync(reader, 0, 511, 2, failedOutput, idle));
        Check(idle.Selections.Count == 0 && idle.Reads.Count == 0, "validation precedes every page command");
        using var image = new MemoryStream(new byte[] { 0xA6 }, writable: false);
        var busy = new Simulation(512) { AlwaysBusy = true };
        var busyError = await ExpectAsync<I2cEepromProgrammingException>(() =>
            I2cEepromProgrammer.ProgramAsync(programmer, 0, 256, image, 0, 1, busy, busy));
        Check(busyError.InnerException is TimeoutException && busyError.VerifiedBytes == 0 &&
            busyError.OperationAddress == 256 && busyError.TargetMayHaveChanged &&
            busy.Writes.Count == 1 && busy.Page == 0, "write timeout preserves the changed-target state");
        var rejected = new Simulation(512) { FailPageOneSelection = true };
        var rejectedError = await ExpectAsync<I2cEepromProgrammingException>(() =>
            I2cEepromProgrammer.ProgramAsync(programmer, 0, 256, image, 0, 1, rejected, rejected));
        Check(!rejectedError.TargetMayHaveChanged && rejected.Writes.Count == 0 && rejected.Page == 0,
            "a rejected page command prevents memory programming");
        var corrupt = new Simulation(512) { CorruptReadback = true };
        var mismatch = await ExpectAsync<I2cEepromProgrammingException>(() =>
            I2cEepromProgrammer.ProgramAsync(programmer, 0, 256, image, 0, 1, corrupt, corrupt));
        Check(mismatch.VerifiedBytes == 0 && mismatch.TargetMayHaveChanged && corrupt.Page == 0,
            "readback differences prevent completion");
        using var canceledWrite = new CancellationTokenSource();
        var canceledBus = new Simulation(512) { AfterWrite = () => canceledWrite.Cancel() };
        var canceledError = await ExpectAsync<I2cEepromProgrammingCanceledException>(() =>
            I2cEepromProgrammer.ProgramAsync(programmer, 0, 256, image, 0, 1, canceledBus, canceledBus,
                token: canceledWrite.Token));
        Check(canceledError.TargetMayHaveChanged && canceledBus.Page == 0,
            "write cancellation retains the changed-target state and selects page zero");
    }

    private static JsonNode Paged(JsonObject root)
        => root["chips"]!.AsArray().Single(x => x!["model"]!.GetValue<string>() == "S-34C04A")!;
    private static JsonNode Ordinary(JsonObject root)
        => root["chips"]!.AsArray().Single(x => x!["model"]!.GetValue<string>() == "S-34C02B")!;

    private static ChipCatalog Load(Action<JsonObject>? mutate = null)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "chips.json");
        JsonObject root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        mutate?.Invoke(root);
        using JsonDocument document = JsonDocument.Parse(root.ToJsonString());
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

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("SPD check failed: " + message);
    }
    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class Simulation(int capacity) : IProgrammerI2cDebugger, IProgrammerI2cAddressProbe
    {
        private int busyPolls;
        public byte[] Memory { get; } = Enumerable.Range(0, capacity).Select(x => (byte)(x ^ (x >> 8) * 0x5A)).ToArray();
        public int Page { get; private set; }
        public List<byte> Selections { get; } = [];
        public List<(byte Device, byte Word, int Length, int Page)> Reads { get; } = [];
        public List<(byte Device, byte Word, byte[] Data, int Page)> Writes { get; } = [];
        public List<byte> Polls { get; } = [];
        public int ReadFailuresRemaining { get; set; }
        public bool FailPageZeroSelection { get; init; }
        public bool FailPageOneSelection { get; init; }
        public bool AlwaysBusy { get; init; }
        public bool CorruptReadback { get; init; }
        public Action? AfterRead { get; init; }
        public Action? AfterWrite { get; init; }
        public bool CanDebugI2c => true;
        public bool CanProbeI2cAddress => true;
        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
            => throw new InvalidOperationException("Only explicit memory and page addresses are used.");
        public Task WriteI2cAsync(byte address, byte[] data, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(speed == I2cSpeed.KHz100, "host speed remains within both device limits");
            if (address is 0x36 or 0x37)
            {
                Check(capacity == 512 && data.SequenceEqual(new byte[] { 0, 0 }),
                    "page commands contain exactly two ignored bytes");
                Selections.Add(address);
                if (address == 0x36 && FailPageZeroSelection || address == 0x37 && FailPageOneSelection)
                    throw new IOException("Page selection rejected.");
                Page = address - 0x36;
                return Task.CompletedTask;
            }
            Check(address is >= 0x50 and <= 0x57 && data.Length is >= 2 and <= 17,
                "memory writes use only ordinary device codes");
            byte word = data[0];
            Check(word % 16 + data.Length - 1 <= 16 && word + data.Length - 1 <= 256,
                "memory writes stay within both page boundaries");
            Writes.Add((address, word, data[1..], Page));
            data.AsSpan(1).CopyTo(Memory.AsSpan(Page * 256 + word));
            busyPolls = 2;
            AfterWrite?.Invoke();
            return Task.CompletedTask;
        }
        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length,
            I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(address is >= 0x50 and <= 0x57 && registerAddress.Length == 1 &&
                registerAddress[0] + length <= 256, "memory reads stay within the selected window");
            Reads.Add((address, registerAddress[0], length, Page));
            if (ReadFailuresRemaining-- > 0) throw new IOException("Read rejected.");
            byte[] data = Memory.AsSpan(Page * 256 + registerAddress[0], length).ToArray();
            if (CorruptReadback && Writes.Count > 0) data[0] ^= 1;
            AfterRead?.Invoke();
            return Task.FromResult(data);
        }
        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Polls.Add(address);
            return Task.FromResult(!AlwaysBusy && busyPolls-- <= 0);
        }
    }
}
