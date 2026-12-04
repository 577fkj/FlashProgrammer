using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class I2cEepromProgramChecks
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "i2c-eeprom-program-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "chips.json");
            ChipCatalog reference = LoadCatalog(path);
            ChipEntry referenceEeprom = reference.Chips.First(chip => chip.Bus == "I2C_EEPROM");
            Check(referenceEeprom.I2cEepromProtocol is not null, "the strict catalog validator exposes EEPROM profile parameters");
            Check(referenceEeprom.WritesAllowed, "supported EEPROM programming is available");
            _ = I2cEepromProgramProfile.FromCatalog(reference, referenceEeprom);

            ChipCatalog catalog = LoadCatalog(path);
            I2cEepromProgramProfile profile = I2cEepromProgramProfile.FromCatalog(catalog,
                catalog.Chips.First(chip => chip.Bus == "I2C_EEPROM"));
            Check(profile.CapacityBytes == 32768 && profile.PageBytes == 64 && profile.BaseAddress7Bit == 0x50 &&
                profile.WordAddressBytes == 2 && profile.WordAddressBits == 15 && profile.WriteCycleTimeoutMs == 100 &&
                profile.Speed == I2cSpeed.KHz100,
                "the write profile uses the validated capacity, page, addressing, speed and ACK-poll timeout");

            await CheckPageWritesAsync(profile);
            await CheckBoundsAndCapabilityGatesAsync(profile);
            await CheckAckTimeoutAsync(path);
            await CheckReadbackFailureAsync(profile);
            await CheckBankBoundaryAsync(path);
            Console.WriteLine("PASS: I2C EEPROM profile gate, page and bank boundaries, ACK polling, bounds, rewrite semantics and readback verification");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task CheckPageWritesAsync(I2cEepromProgramProfile profile)
    {
        var sim = new EepromSimulation(profile, addressPins: 5) { BusyProbesAfterWrite = 2 };
        byte[] data = [0xF0, 0xE0, 0xC0, 0x80, 0x00];
        using var image = new MemoryStream([0xAA, 0xBB, .. data], writable: false);
        long written = await I2cEepromProgrammer.ProgramAsync(profile, 5, 0x3E, image, 2, data.Length, sim, sim);
        Check(written == data.Length && sim.ReadMemory(0x3E, data.Length).SequenceEqual(data),
            "program writes and verifies the requested bytes");
        Check(sim.WriteCalls.Count == 2 && sim.WriteCalls[0] is { MemoryAddress: 0x3E, DataLength: 2 } &&
            sim.WriteCalls[1] is { MemoryAddress: 0x40, DataLength: 3 },
            "page writes split at the absolute 64-byte EEPROM page boundary");
        Check(sim.WriteCalls.All(call => call.DeviceAddress == 0x55) && sim.ProbeCalls >= 6 &&
            sim.ProbeAddresses.All(address => address == 0x55),
            "ACK polling uses the selected pin address and waits for both page writes");

        sim.Seed(0x100, [0x00]);
        using var rewrite = new MemoryStream([0xFF], writable: false);
        await I2cEepromProgrammer.ProgramAsync(profile, 5, 0x100, rewrite, 0, 1, sim, sim);
        Check(sim.ReadMemory(0x100, 1)[0] == 0xFF,
            "EEPROM programming does not apply NOR's erase-before-zero-to-one restriction");
    }

    private static async Task CheckBoundsAndCapabilityGatesAsync(I2cEepromProgramProfile profile)
    {
        var sim = new EepromSimulation(profile, addressPins: 0);
        using var image = new MemoryStream([0x01, 0x02], writable: false);
        await ExpectAsync<ArgumentOutOfRangeException>(() => I2cEepromProgrammer.ProgramAsync(profile, 0,
            profile.CapacityBytes - 1, image, 0, 2, sim, sim));
        await ExpectAsync<ArgumentOutOfRangeException>(() => I2cEepromProgrammer.ProgramAsync(profile, 8,
            0, image, 0, 1, sim, sim));
        Check(sim.WriteCalls.Count == 0 && sim.ReadCalls == 0 && sim.ProbeCalls == 0,
            "invalid capacity and address-pin ranges fail before I2C access");

        sim.CanProbeI2cAddress = false;
        await ExpectAsync<InvalidOperationException>(() => I2cEepromProgrammer.ProgramAsync(profile, 0,
            0, image, 0, 1, sim, sim));
        Check(sim.WriteCalls.Count == 0, "missing ACK polling support blocks writes before target access");
    }

    private static async Task CheckAckTimeoutAsync(string path)
    {
        ChipCatalog catalog = LoadCatalog(path, root =>
            root["chips"]![FindEeprom(root)]!["timeoutsMs"]!["writeCycle"] = 2);
        I2cEepromProgramProfile profile = I2cEepromProgramProfile.FromCatalog(catalog,
            catalog.Chips.First(chip => chip.Bus == "I2C_EEPROM"));
        var sim = new EepromSimulation(profile, addressPins: 0) { NeverAcknowledgeAfterWrite = true };
        using var image = new MemoryStream([0x3F], writable: false);
        I2cEepromProgrammingException error = await ExpectAsync<I2cEepromProgrammingException>(() =>
            I2cEepromProgrammer.ProgramAsync(profile, 0, 0x20, image, 0, 1, sim, sim));
        Check(error.InnerException is TimeoutException && error.TargetMayHaveChanged && error.VerifiedBytes == 0 &&
            sim.WriteCalls.Count == 1 && sim.ReadCalls == 0 && sim.ProbeCalls > 1,
            "a missing ACK times out without retrying a potentially completed page write");
    }

    private static async Task CheckReadbackFailureAsync(I2cEepromProgramProfile profile)
    {
        var sim = new EepromSimulation(profile, addressPins: 1) { DropWrites = true };
        using var image = new MemoryStream([0x42], writable: false);
        I2cEepromProgrammingException error = await ExpectAsync<I2cEepromProgrammingException>(() =>
            I2cEepromProgrammer.ProgramAsync(profile, 1, 0x200, image, 0, 1, sim, sim));
        Check(error.TargetMayHaveChanged && error.InnerException is IOException && sim.WriteCalls.Count == 1 &&
            sim.ReadCalls == 1,
            "readback mismatch reports possible modification and does not repeat the write");
    }

    private static async Task CheckBankBoundaryAsync(string path)
    {
        ChipCatalog catalog = LoadCatalog(path, root =>
        {
            JsonObject parameters = root["protocolProfiles"]!["i2c-word16"]!["parameters"]!.AsObject();
            parameters["bankAddressBits"] = 1;
            parameters["pinAddressBits"] = 2;
            foreach (JsonNode? chip in root["chips"]!.AsArray().Where(chip => chip!["bus"]!.GetValue<string>() == "I2C_EEPROM"))
                chip!["geometry"]!["capacityBytes"] = 65536;
        });
        I2cEepromProgramProfile profile = I2cEepromProgramProfile.FromCatalog(catalog,
            catalog.Chips.First(chip => chip.Bus == "I2C_EEPROM"));
        var sim = new EepromSimulation(profile, addressPins: 2);
        using var image = new MemoryStream([0x10, 0x20, 0x30, 0x40], writable: false);
        await I2cEepromProgrammer.ProgramAsync(profile, 2, 0x7FFE, image, 0, 4, sim, sim);
        Check(sim.ReadMemory(0x7FFE, 4).SequenceEqual(new byte[] { 0x10, 0x20, 0x30, 0x40 }) &&
            sim.WriteCalls.Count == 2 && sim.WriteCalls[0] is { DeviceAddress: 0x52, MemoryAddress: 0x7FFE, DataLength: 2 } &&
            sim.WriteCalls[1] is { DeviceAddress: 0x56, MemoryAddress: 0x8000, DataLength: 2 },
            "writes split at the word-address bank boundary and select the next control-address bank");
    }

    private static ChipCatalog LoadCatalog(string path, Action<JsonObject>? mutate = null)
    {
        JsonObject root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "chips.json")))!.AsObject();

        mutate?.Invoke(root);
        File.WriteAllText(path, root.ToJsonString());
        return ChipCatalog.Load(path);
    }

    private static int FindEeprom(JsonObject root)
    {
        JsonArray chips = root["chips"]!.AsArray();
        for (int i = 0; i < chips.Count; i++)
            if (chips[i]!["bus"]!.GetValue<string>() == "I2C_EEPROM") return i;
        throw new InvalidOperationException("No I2C EEPROM record in catalog.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("I2C EEPROM programming check failed: " + message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action().ConfigureAwait(false); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class EepromSimulation : IProgrammerI2cDebugger, IProgrammerI2cAddressProbe
    {
        private readonly byte[] memory;
        private readonly byte addressPins;

        public EepromSimulation(I2cEepromProgramProfile profile, byte addressPins)
        {
            Profile = profile;
            this.addressPins = addressPins;
            memory = Enumerable.Repeat((byte)0xFF, checked((int)profile.CapacityBytes)).ToArray();
        }

        public I2cEepromProgramProfile Profile { get; }
        public bool CanDebugI2c { get; set; } = true;
        public bool CanProbeI2cAddress { get; set; } = true;
        public int BusyProbesAfterWrite { get; set; }
        public bool NeverAcknowledgeAfterWrite { get; set; }
        public bool DropWrites { get; set; }
        public int ProbeCalls { get; private set; }
        public int ReadCalls { get; private set; }
        public List<byte> ProbeAddresses { get; } = [];
        public List<(byte DeviceAddress, long MemoryAddress, int DataLength)> WriteCalls { get; } = [];
        private int busyProbesRemaining;

        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
            => Task.FromResult(Array.Empty<byte>());

        public Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (speed != Profile.Speed) throw new InvalidOperationException("Unexpected I2C speed.");
            if (payload.Length <= Profile.WordAddressBytes || payload.Length > 4095)
                throw new InvalidOperationException("Unexpected EEPROM write length.");
            long memoryAddress = DecodeAddress(address, payload.AsSpan(0, Profile.WordAddressBytes));
            int dataLength = payload.Length - Profile.WordAddressBytes;
            if (memoryAddress % Profile.PageBytes + dataLength > Profile.PageBytes)
                throw new InvalidOperationException("Write crossed an EEPROM page.");
            WriteCalls.Add((address, memoryAddress, dataLength));
            if (!DropWrites) payload.AsSpan(Profile.WordAddressBytes).CopyTo(memory.AsSpan(checked((int)memoryAddress)));
            busyProbesRemaining = BusyProbesAfterWrite;
            return Task.CompletedTask;
        }

        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length,
            I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (speed != Profile.Speed) throw new InvalidOperationException("Unexpected I2C speed.");
            long memoryAddress = DecodeAddress(address, registerAddress);
            ReadCalls++;
            return Task.FromResult(ReadMemory(memoryAddress, length));
        }

        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (speed != Profile.Speed) throw new InvalidOperationException("Unexpected I2C speed.");
            ProbeCalls++;
            ProbeAddresses.Add(address);
            if (NeverAcknowledgeAfterWrite) return Task.FromResult(false);
            if (busyProbesRemaining > 0)
            {
                busyProbesRemaining--;
                return Task.FromResult(false);
            }
            return Task.FromResult(true);
        }

        public void Seed(long address, byte[] data) => data.CopyTo(memory, checked((int)address));

        public byte[] ReadMemory(long address, int length)
        {
            var result = new byte[length];
            Array.Copy(memory, checked((int)address), result, 0, length);
            return result;
        }

        private long DecodeAddress(byte deviceAddress, ReadOnlySpan<byte> wordAddress)
        {
            if (wordAddress.Length != Profile.WordAddressBytes)
                throw new InvalidOperationException("Unexpected EEPROM word-address width.");
            byte expected = Profile.GetDeviceAddress(0, addressPins);
            int variableBits = Profile.BankAddressBits + Profile.PinAddressBits;
            int pinMask = (1 << Profile.PinAddressBits) - 1;
            int bankMask = (1 << Profile.BankAddressBits) - 1;
            int selection = deviceAddress & ((1 << variableBits) - 1);
            int pins = selection & pinMask;
            int bank = (selection >> Profile.PinAddressBits) & bankMask;
            if (pins != addressPins || (deviceAddress & ~((1 << variableBits) - 1)) !=
                (expected & ~((1 << variableBits) - 1)))
                throw new InvalidOperationException("Unexpected EEPROM I2C address.");
            long word = 0;
            foreach (byte value in wordAddress) word = (word << 8) | value;
            if (word >= Profile.BankWindowBytes) throw new InvalidOperationException("Word address exceeds bank window.");
            return bank * Profile.BankWindowBytes + word;
        }
    }
}
