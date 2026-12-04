using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class I2cEepromReadChecks
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "i2c-eeprom-read-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "chips.json");
            ChipCatalog catalog = Load(path);
            ChipEntry chip = catalog.Chips.First(entry => entry.Bus == "I2C_EEPROM");
            I2cEepromReadProfile profile = I2cEepromReadProfile.FromCatalog(catalog, chip);
            Check(profile.CapacityBytes == 32768 &&
                profile.WordAddressBytes == 2 && profile.WordAddressBits == 15 && profile.PinAddressBits == 3 &&
                profile.Speed == I2cSpeed.KHz100, "read-only catalog entries provide a bounded manual address profile");
            _ = I2cEepromProgramProfile.FromCatalog(catalog, chip);
            Expect<ArgumentException>(() => I2cEepromReadProfile.FromCatalog(Load(path), chip));
            Expect<NotSupportedException>(() => I2cEepromReadProfile.FromCatalog(catalog, catalog.Chips.First()));
            File.Delete(path);
            _ = I2cEepromReadProfile.FromCatalog(catalog, chip);
            CheckClockSelection(path);
            await CheckFullRangeAndFramingAsync(profile);
            await CheckBanksAndWordWidthsAsync(path);
            await CheckGatesAsync(profile);
            await CheckReadRecoveryAsync(profile);
            await CheckPartialFailuresAsync(profile);
            await CheckStreamingAndCancellationAsync(profile);
            Console.WriteLine("PASS: I2C EEPROM read-only catalog gate, full-range streaming, word/bank/pin mapping, repeated-read consistency, bounded recovery, partial failures and cancellation");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void CheckClockSelection(string path)
    {
        foreach ((int clock, I2cSpeed speed) in new[]
        {
            (20_000, I2cSpeed.KHz20), (99_999, I2cSpeed.KHz20), (100_000, I2cSpeed.KHz100),
            (399_999, I2cSpeed.KHz100), (400_000, I2cSpeed.KHz400), (749_999, I2cSpeed.KHz400),
            (750_000, I2cSpeed.KHz750), (1_000_000, I2cSpeed.KHz750)
        })
        {
            ChipCatalog catalog = Load(path, root =>
            {
                foreach (JsonNode? chip in EepromChips(root)) chip!["clockHz"] = clock;
            });
            Check(Profile(catalog).Speed == speed, "I2C clock never exceeds the selected catalog limit");
        }
        ChipCatalog slow = Load(path, root =>
        {
            foreach (JsonNode? chip in EepromChips(root)) chip!["clockHz"] = 19_999;
        });
        Expect<NotSupportedException>(() => Profile(slow));
    }

    private static async Task CheckFullRangeAndFramingAsync(I2cEepromReadProfile profile)
    {
        var bus = new Simulation(profile, 5);
        using var output = new MemoryStream();
        var progress = new ProgressRecorder();
        long read = await I2cEepromReader.ReadAsync(profile, 5, 0, profile.CapacityBytes, output, bus, progress);
        Check(read == profile.CapacityBytes && output.ToArray().SequenceEqual(Expected(0, (int)read)),
            "the complete EEPROM range reaches the destination");
        Check(bus.Calls.Count == 256 && bus.Calls.All(call => call.DeviceAddress == 0x55 && call.Length == 256) &&
            bus.Calls[0].WordAddress.SequenceEqual(new byte[] { 0, 0 }) &&
            bus.Calls[1].WordAddress.SequenceEqual(new byte[] { 0, 0 }) &&
            bus.Calls[2].WordAddress.SequenceEqual(new byte[] { 1, 0 }) &&
            progress.Values.SequenceEqual(Enumerable.Range(1, 128).Select(index => index * 256L)),
            "reads use big-endian word addresses and pin-selected control addresses in bounded chunks");

        using var unaligned = new MemoryStream();
        var unalignedBus = new Simulation(profile, 0);
        await I2cEepromReader.ReadAsync(profile, 0, 0x3F, 4097, unaligned, unalignedBus);
        Check(unalignedBus.Calls.Select(call => call.Length).SequenceEqual(Enumerable.Repeat(256, 32).Concat(new[] { 1, 1 })) &&
            unaligned.ToArray().SequenceEqual(Expected(0x3F, 4097)),
            "sequential reads need not split at EEPROM write-page boundaries");
        using var tail = new MemoryStream();
        var tailBus = new Simulation(profile, 7);
        await I2cEepromReader.ReadAsync(profile, 7, profile.CapacityBytes - 1, 1, tail, tailBus);
        Check(tailBus.Calls.Count == 2 && tailBus.Calls.All(call => call.WordAddress.SequenceEqual(new byte[] { 0x7F, 0xFF })) &&
            tail.ToArray().SequenceEqual(Expected(profile.CapacityBytes - 1, 1)), "the last EEPROM byte does not wrap");
    }

    private static async Task CheckBanksAndWordWidthsAsync(string path)
    {
        ChipCatalog catalog = Load(path, root =>
        {
            JsonNode parameters = root["protocolProfiles"]!["i2c-word16"]!["parameters"]!;
            parameters["wordAddressBytes"] = 1;
            parameters["wordAddressBits"] = 8;
            parameters["bankAddressBits"] = 2;
            parameters["pinAddressBits"] = 1;
            foreach (JsonNode? chip in EepromChips(root)) chip!["geometry"]!["capacityBytes"] = 1024;
        });
        I2cEepromReadProfile profile = Profile(catalog);
        var bus = new Simulation(profile, 1);
        using var output = new MemoryStream();
        await I2cEepromReader.ReadAsync(profile, 1, 0xFE, 260, output, bus);
        Check(bus.Calls.Select(call => call.DeviceAddress).SequenceEqual(new byte[] { 0x51, 0x51, 0x53, 0x53, 0x55, 0x55 }) &&
            bus.Calls.Select(call => call.Length).SequenceEqual(new[] { 2, 2, 256, 256, 2, 2 }) &&
            bus.Calls.Select(call => call.WordAddress.Single()).SequenceEqual(new byte[] { 0xFE, 0xFE, 0, 0, 0, 0 }) &&
            output.ToArray().SequenceEqual(Expected(0xFE, 260)), "one-byte word addresses split at every control-address bank");
    }

    private static async Task CheckGatesAsync(I2cEepromReadProfile profile)
    {
        var bus = new Simulation(profile, 0);
        using var output = new MemoryStream();
        foreach ((long address, long length) in new[]
        {
            (-1L, 1L), (0L, 0L), (0L, -1L), (profile.CapacityBytes, 1L),
            (profile.CapacityBytes - 1, 2L), (1L, long.MaxValue)
        })
            await ExpectAsync<ArgumentOutOfRangeException>(() =>
                I2cEepromReader.ReadAsync(profile, 0, address, length, output, bus));
        await ExpectAsync<ArgumentOutOfRangeException>(() => I2cEepromReader.ReadAsync(profile, 8, 0, 1, output, bus));
        using var readOnly = new MemoryStream([0], writable: false);
        await ExpectAsync<ArgumentException>(() => I2cEepromReader.ReadAsync(profile, 0, 0, 1, readOnly, bus));
        bus.CanDebugI2c = false;
        await ExpectAsync<InvalidOperationException>(() => I2cEepromReader.ReadAsync(profile, 0, 0, 1, output, bus));
        Check(bus.Calls.Count == 0 && output.Length == 0, "invalid ranges, pins, streams and capabilities fail before bus access");
        Expect<ArgumentOutOfRangeException>(() => profile.GetDeviceAddress(-1, 0));
        Expect<ArgumentOutOfRangeException>(() => profile.BuildWordAddress(profile.CapacityBytes));
    }

    private static async Task CheckReadRecoveryAsync(I2cEepromReadProfile profile)
    {
        foreach (string failure in new[] { "short", "long", "null", "transport", "different" })
        foreach (int failures in new[] { 1, 3 })
        foreach (int failureCall in new[] { 3, 4 })
        {
            int failedCalls = failure == "different" ? failures * 2 : failures;
            int discardedCalls = failedCalls + (failure != "different" && failureCall == 4 ? 1 : 0);
            var bus = new Simulation(profile, 0) { Failure = failure, FailureCall = failureCall, FailureCount = failedCalls };
            using var output = new MemoryStream();
            var progress = new ProgressRecorder();
            long read = await I2cEepromReader.ReadAsync(profile, 0, 0x20, 600, output, bus, progress);
            Check(read == 600 && output.ToArray().SequenceEqual(Expected(0x20, 600)) &&
                progress.Values.SequenceEqual(new long[] { 256, 512, 600 }) && bus.Calls.Count == 6 + discardedCalls,
                "transient failures do not duplicate output or progress");
            Check(bus.Calls.Skip(2).Take(discardedCalls + 2).All(call => call.DeviceAddress == 0x50 &&
                call.WordAddress.SequenceEqual(new byte[] { 1, 0x20 }) && call.Length == 256),
                "each retry resends the same device address, word address and chunk length");
        }
    }

    private static async Task CheckPartialFailuresAsync(I2cEepromReadProfile profile)
    {
        foreach (string failure in new[] { "short", "long", "null", "transport", "different" })
        {
            var bus = new Simulation(profile, 0) { Failure = failure, FailureCall = 3, FailureCount = int.MaxValue };
            using var output = new MemoryStream();
            var progress = new ProgressRecorder();
            I2cEepromReadException error = await ExpectAsync<I2cEepromReadException>(() =>
                I2cEepromReader.ReadAsync(profile, 0, 0x20, 8192, output, bus, progress));
            Check(error.BytesWritten == 256 && error.OperationAddress == 0x120 && error.InnerException is IOException &&
                output.ToArray().SequenceEqual(Expected(0x20, 256)) && bus.Calls.Count == (failure == "different" ? 10 : 6) &&
                progress.Values.SequenceEqual(new long[] { 256 }),
                "persistent read failures stop after four attempts and retain confirmed output and position");
            if (failure == "transport")
                Check(error.InnerException?.Message == "simulated I2C NACK", "the final transfer error remains available");
        }
        var invalidBus = new Simulation(profile, 0) { Failure = "configuration", FailureCall = 3 };
        using var invalidOutput = new MemoryStream();
        I2cEepromReadException invalidError = await ExpectAsync<I2cEepromReadException>(() =>
            I2cEepromReader.ReadAsync(profile, 0, 0, 8192, invalidOutput, invalidBus));
        Check(invalidBus.Calls.Count == 3 && invalidError.InnerException is InvalidOperationException,
            "configuration errors stop without retrying");
        var healthyBus = new Simulation(profile, 0);
        using var destination = new WriteOnlyDestination { FailWrite = 2 };
        I2cEepromReadException streamError = await ExpectAsync<I2cEepromReadException>(() =>
            I2cEepromReader.ReadAsync(profile, 0, 0, 8192, destination, healthyBus));
        Check(streamError.BytesWritten == 256 && streamError.OperationAddress == 256 &&
            destination.Data.SequenceEqual(Expected(0, 256)) && healthyBus.Calls.Count == 4,
            "destination failures stop without retrying reads or writes");
    }

    private static async Task CheckStreamingAndCancellationAsync(I2cEepromReadProfile profile)
    {
        var bus = new Simulation(profile, 0);
        using var output = new WriteOnlyDestination();
        await I2cEepromReader.ReadAsync(profile, 0, 0, 8193, output, bus);
        Check(output.Data.SequenceEqual(Expected(0, 8193)) && output.MaximumWrite == 256,
            "a non-seekable destination receives at most one bounded chunk per write");

        using var cancellation = new CancellationTokenSource();
        var cancelledBus = new Simulation(profile, 0) { AfterRead = count => { if (count == 3) cancellation.Cancel(); } };
        using var partial = new MemoryStream();
        I2cEepromReadCanceledException error = await ExpectAsync<I2cEepromReadCanceledException>(() =>
            I2cEepromReader.ReadAsync(profile, 0, 0, 8192, partial, cancelledBus, token: cancellation.Token));
        Check(error.BytesWritten == 256 && error.OperationAddress == 256 && error.CancellationToken == cancellation.Token &&
            partial.ToArray().SequenceEqual(Expected(0, 256)), "cancellation preserves diagnostic progress without publishing an in-flight response");
        int callCount = cancelledBus.Calls.Count;
        await ExpectAsync<OperationCanceledException>(() =>
            I2cEepromReader.ReadAsync(profile, 0, 0, 1, partial, cancelledBus, token: cancellation.Token));
        Check(cancelledBus.Calls.Count == callCount, "pre-cancellation performs no I2C access");

        using var retryCancellation = new CancellationTokenSource();
        var retryBus = new Simulation(profile, 0)
        {
            Failure = "transport", FailureCall = 3,
            AfterRead = count => { if (count == 3) retryCancellation.Cancel(); }
        };
        using var retryOutput = new MemoryStream();
        I2cEepromReadCanceledException retryError = await ExpectAsync<I2cEepromReadCanceledException>(() =>
            I2cEepromReader.ReadAsync(profile, 0, 0, 8192, retryOutput, retryBus, token: retryCancellation.Token));
        Check(retryError.BytesWritten == 256 && retryError.OperationAddress == 256 &&
            retryError.CancellationToken == retryCancellation.Token && retryBus.Calls.Count == 3 &&
            retryOutput.ToArray().SequenceEqual(Expected(0, 256)),
            "cancellation during read recovery stops further attempts and preserves confirmed output");
    }

    private static ChipCatalog Load(string path, Action<JsonObject>? mutate = null)
    {
        JsonObject root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "chips.json")))!.AsObject();
        root["chips"] = new JsonArray(root["chips"]!.AsArray().Where(chip => chip!["profile"] is not null)
            .Select(chip => chip!.DeepClone()).ToArray());
        mutate?.Invoke(root);
        File.WriteAllText(path, root.ToJsonString());
        using JsonDocument document = JsonDocument.Parse(root.ToJsonString());
        var lengths = new Dictionary<string, int>();
        foreach (JsonProperty profile in document.RootElement.GetProperty("protocolProfiles").EnumerateObject())
            lengths[profile.Name] = profile.Value.GetProperty("readId").TryGetProperty("lengthBytes", out JsonElement length)
                ? length.GetInt32() : 0;
        return (ChipCatalog)typeof(ChipCatalog).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
            .Invoke([path, string.Empty, document.RootElement, lengths]);
    }

    private static IEnumerable<JsonNode?> EepromChips(JsonObject root)
        => root["chips"]!.AsArray().Where(chip => chip!["bus"]!.GetValue<string>() == "I2C_EEPROM");

    private static I2cEepromReadProfile Profile(ChipCatalog catalog)
        => I2cEepromReadProfile.FromCatalog(catalog, catalog.Chips.First(chip => chip.Bus == "I2C_EEPROM"));

    private static byte[] Expected(long address, int length)
        => Enumerable.Range(0, length).Select(index => (byte)(((address + index) * 37) ^ ((address + index) >> 8) ^ 0x5A)).ToArray();

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("I2C EEPROM read check failed: " + message);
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

    private sealed class ProgressRecorder : IProgress<long>
    {
        public List<long> Values { get; } = [];
        public void Report(long value) => Values.Add(value);
    }

    private sealed record ReadCall(byte DeviceAddress, byte[] WordAddress, int Length);

    private sealed class Simulation(I2cEepromReadProfile profile, byte pins) : IProgrammerI2cDebugger
    {
        public bool CanDebugI2c { get; set; } = true;
        public List<ReadCall> Calls { get; } = [];
        public string? Failure { get; init; }
        public int FailureCall { get; init; }
        public int FailureCount { get; init; } = 1;
        public Action<int>? AfterRead { get; init; }

        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
            => throw new InvalidOperationException("EEPROM reads must not scan or infer a model from ACK.");

        public Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
            => throw new InvalidOperationException("EEPROM reads must never write target data.");

        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length,
            I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Check(speed == profile.Speed && length is > 0 and <= 256 && registerAddress.Length == profile.WordAddressBytes,
                "simulation received the profile speed and bounded random-read frame");
            int pinMask = (1 << profile.PinAddressBits) - 1;
            int bankMask = (1 << profile.BankAddressBits) - 1;
            int variableMask = (1 << (profile.BankAddressBits + profile.PinAddressBits)) - 1;
            Check((address & pinMask) == pins && (address & ~variableMask) == profile.BaseAddress7Bit,
                "simulation received the selected pins and fixed control-address bits");
            long word = 0;
            foreach (byte value in registerAddress) word = (word << 8) | value;
            long memoryAddress = ((address >> profile.PinAddressBits) & bankMask) * profile.BankWindowBytes + word;
            Check(word + length <= profile.BankWindowBytes && memoryAddress + length <= profile.CapacityBytes,
                "a read cannot wrap a bank or the selected capacity");
            Calls.Add(new ReadCall(address, registerAddress.ToArray(), length));
            AfterRead?.Invoke(Calls.Count);
            if (FailureCall > 0 && Calls.Count >= FailureCall && Calls.Count - FailureCall < FailureCount)
            {
                if (Failure == "transport") throw new IOException("simulated I2C NACK");
                if (Failure == "configuration") throw new InvalidOperationException("simulated invalid session");
                if (Failure == "null") return Task.FromResult<byte[]>(null!);
                if (Failure == "short") length--;
                if (Failure == "long") length++;
                if (Failure == "different" && Calls.Count % 2 == 0)
                {
                    byte[] data = Expected(memoryAddress, length);
                    data[0] ^= 1;
                    return Task.FromResult(data);
                }
            }
            return Task.FromResult(Expected(memoryAddress, length));
        }
    }

    private sealed class WriteOnlyDestination : Stream
    {
        private readonly MemoryStream inner = new();
        private int writes;
        public byte[] Data => inner.ToArray();
        public int MaximumWrite { get; private set; }
        public int FailWrite { get; init; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (++writes == FailWrite) throw new IOException("simulated destination failure");
            MaximumWrite = Math.Max(MaximumWrite, buffer.Length);
            return inner.WriteAsync(buffer, token);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
