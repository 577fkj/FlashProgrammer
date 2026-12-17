using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class I2cDirectAddressChecks
{
    private static readonly string[] Models =
        ["AT24C01", "AT24C01_no_addr", "X24C01_no_addr", "X24C01", "_24C01_no_addr", "24C01_no_addr"];

    public static async Task RunAsync()
    {
        ChipCatalog catalog = Load();
        foreach (string model in Models)
        {
            ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == model);
            var profile = I2cEepromReadProfile.FromCatalog(catalog, chip);
            Check(profile.ControlByteAddressBits == 7 && profile.WordAddressBytes == 0 &&
                profile.WordAddressBits == 0 && profile.BankWindowBytes == 128 &&
                profile.PinAddressBits == 0 && profile.BankAddressBits == 0 &&
                profile.Speed == I2cSpeed.KHz100 && chip.WritesAllowed,
                model + " provides a seven-bit control-byte memory address");
            for (int address = 0; address < 128; address++)
            {
                Check(profile.GetDeviceAddress(address, 0) == address &&
                    profile.BuildWordAddress(address).Length == 0,
                    model + " maps every memory address without a separate address byte");
            }
            Expect<ArgumentOutOfRangeException>(() => profile.GetDeviceAddress(-1, 0));
            Expect<ArgumentOutOfRangeException>(() => profile.GetDeviceAddress(128, 0));
            Expect<ArgumentOutOfRangeException>(() => profile.GetDeviceAddress(0, 1));
            Expect<ArgumentOutOfRangeException>(() => profile.BuildWordAddress(128));
            Check(profile.GetAddressPins(0) == 0, "direct addressing has no address pins");
            Expect<ArgumentOutOfRangeException>(() => profile.GetAddressPins(0x50));
            Expect<NotSupportedException>(() => I2cEepromReadProfile.FromCatalog(catalog, chip, deviceAddress7Bit: 0));

            var bus = new Simulation();
            using var output = new MemoryStream();
            await I2cEepromReader.ReadAsync(profile, 0, 0, 128, output, bus);
            Check(output.ToArray().SequenceEqual(bus.Memory) && bus.Reads.Count == 2 &&
                bus.Reads.All(x => x == (0, 128)), "full-array reads start with address 00h twice");
            using var tail = new MemoryStream();
            await I2cEepromReader.ReadAsync(profile, 0, 127, 1, tail, bus);
            Check(tail.ToArray().SequenceEqual(bus.Memory[127..]) &&
                bus.Reads.TakeLast(2).All(x => x == (127, 1)), "last-byte reads use address 7Fh");

            var programmer = I2cEepromProgramProfile.FromCatalog(catalog, chip);
            byte[] data = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
            using var image = new MemoryStream(data, writable: false);
            await I2cEepromProgrammer.ProgramAsync(programmer, 0, 1, image, 0, data.Length, bus, bus);
            Check(bus.Writes.Select(x => (x.Address, x.Data.Length)).SequenceEqual(
                new (byte, int)[] { (1, 3), (4, 4), (8, 1) }) &&
                bus.Memory[1..9].SequenceEqual(data) &&
                bus.Polls.SequenceEqual(new byte[] { 1, 1, 1, 4, 4, 4, 8, 8, 8 }),
                "unaligned writes send only data, split at four-byte pages and poll the same word address");
            Check(bus.Reads.TakeLast(3).SequenceEqual(new (byte, int)[] { (1, 3), (4, 4), (8, 1) }),
                "each written page is read back with its original control-byte address");
        }
        CheckValidation();
        await CheckFailureHandlingAsync(catalog);
        Console.WriteLine("PASS: I2C direct-address profiles, all 128 addresses, four-byte page writes, ACK polling, readback, bounded recovery and validation");
    }

    private static void CheckValidation()
    {
        foreach (string field in new[] { "baseAddress7Bit", "wordAddressBytes", "wordAddressBits",
            "bankAddressBits", "pinAddressBits" })
            Expect<InvalidDataException>(() => Load(root => Direct(root)["i2cRead"]![field] = 1));
        Expect<InvalidDataException>(() => Load(root => Direct(root)["i2cRead"]!["controlByteAddressBits"] = 6));
        Expect<InvalidDataException>(() => Load(root => Direct(root)["geometry"]!["capacityBytes"] = 64));
        Expect<InvalidDataException>(() => Load(root => Direct(root)["i2cRead"]!.AsObject().Remove("controlByteAddressBits")));
        Expect<InvalidDataException>(() => Load(root => Direct(root)["features"]!["i2c"]!["address"] = true));
        Expect<InvalidDataException>(() => Load(root =>
        {
            JsonNode ordinary = root["chips"]!.AsArray().Single(x => x!["model"]!.GetValue<string>() == "_24C01")!;
            ordinary["i2cRead"]!["wordAddressBytes"] = 0;
        }));
    }

    private static async Task CheckFailureHandlingAsync(ChipCatalog catalog)
    {
        ChipEntry chip = catalog.SelectableChips.Single(x => x.Model == "X24C01");
        var reader = I2cEepromReadProfile.FromCatalog(catalog, chip);
        var recovered = new Simulation { ReadFailuresRemaining = 1 };
        using var output = new MemoryStream();
        await I2cEepromReader.ReadAsync(reader, 0, 0x78, 8, output, recovered);
        Check(recovered.Reads.Count == 3 && recovered.Reads.All(x => x == (0x78, 8)) &&
            output.ToArray().SequenceEqual(recovered.Memory[0x78..]), "read retries resend the complete requested address");
        var programmer = I2cEepromProgramProfile.FromCatalog(catalog, chip);
        using var image = new MemoryStream(new byte[] { 0x12 }, writable: false);
        var busy = new Simulation { AlwaysBusy = true };
        I2cEepromProgrammingException timeout = await ExpectAsync<I2cEepromProgrammingException>(() =>
            I2cEepromProgrammer.ProgramAsync(programmer, 0, 0x7F, image, 0, 1, busy, busy));
        Check(timeout.InnerException is TimeoutException && timeout.VerifiedBytes == 0 &&
            timeout.OperationAddress == 0x7F && timeout.TargetMayHaveChanged &&
            busy.Writes.Count == 1 && busy.Polls.All(x => x == 0x7F),
            "write timeout retains the exact operation address and changed-target state");
        var mismatchBus = new Simulation { CorruptWriteReadback = true };
        I2cEepromProgrammingException mismatch = await ExpectAsync<I2cEepromProgrammingException>(() =>
            I2cEepromProgrammer.ProgramAsync(programmer, 0, 3, image, 0, 1, mismatchBus, mismatchBus));
        Check(mismatch.VerifiedBytes == 0 && mismatch.OperationAddress == 3 &&
            mismatch.TargetMayHaveChanged, "readback mismatch prevents a page from being counted");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var idle = new Simulation();
        await ExpectAsync<OperationCanceledException>(() =>
            I2cEepromReader.ReadAsync(reader, 0, 0, 1, output, idle, token: cancelled.Token));
        Check(idle.Reads.Count == 0, "cancellation precedes any transfer");
        await ExpectAsync<ArgumentOutOfRangeException>(() =>
            I2cEepromReader.ReadAsync(reader, 0, 127, 2, output, idle));
        Check(idle.Reads.Count == 0, "range validation precedes any transfer");
    }

    private static JsonNode Direct(JsonObject root)
        => root["chips"]!.AsArray().Single(x => x!["model"]!.GetValue<string>() == "X24C01")!;

    private static ChipCatalog Load(Action<JsonObject>? mutate = null)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "chips.json");
        JsonObject root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        mutate?.Invoke(root);
        using JsonDocument document = JsonDocument.Parse(root.ToJsonString());
        try
        {
            var lengths = (Dictionary<string, int>)typeof(ChipCatalog).Assembly.GetType("FlashProgrammer.Chips.CatalogValidator")!
                .GetMethod("Validate", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [document.RootElement])!;
            return (ChipCatalog)typeof(ChipCatalog).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
                .Invoke([path, string.Empty, document.RootElement, lengths]);
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("I2C direct-address check failed: " + message);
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

    private sealed class Simulation : IProgrammerI2cDebugger, IProgrammerI2cAddressProbe
    {
        private int busyPolls;
        public byte[] Memory { get; } = Enumerable.Range(0, 128).Select(x => (byte)(x ^ 0xA5)).ToArray();
        public List<(byte Address, int Length)> Reads { get; } = [];
        public List<(byte Address, byte[] Data)> Writes { get; } = [];
        public List<byte> Polls { get; } = [];
        public int ReadFailuresRemaining { get; set; }
        public bool AlwaysBusy { get; init; }
        public bool CorruptWriteReadback { get; init; }
        public bool CanDebugI2c => true;
        public bool CanProbeI2cAddress => true;

        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
            => throw new InvalidOperationException("Direct-address transfers use explicit memory addresses.");

        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length,
            I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(speed == I2cSpeed.KHz100 && registerAddress.Length == 0 &&
                length > 0 && address + length <= 128, "direct reads contain no separate word-address bytes");
            Reads.Add((address, length));
            if (ReadFailuresRemaining > 0)
            {
                ReadFailuresRemaining--;
                throw new IOException("Simulated address NACK.");
            }
            byte[] data = Memory[address..(address + length)];
            if (CorruptWriteReadback && Writes.Count > 0) data[0] ^= 1;
            return Task.FromResult(data);
        }

        public Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(speed == I2cSpeed.KHz100 && payload.Length is > 0 and <= 4 &&
                address / 4 == (address + payload.Length - 1) / 4 && address + payload.Length <= 128,
                "direct writes remain inside one four-byte page");
            Writes.Add((address, payload.ToArray()));
            payload.CopyTo(Memory, address);
            busyPolls = 2;
            return Task.CompletedTask;
        }

        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(speed == I2cSpeed.KHz100, "ACK polling retains the selected clock");
            Polls.Add(address);
            return Task.FromResult(!AlwaysBusy && busyPolls-- <= 0);
        }
    }
}
