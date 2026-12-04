using System.Reflection;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

internal static class DetectionChecks
{
    public static async Task RunAsync()
    {
        Cache();
        await Geometry();
        await Adapters();
        await Passive();
        await Controllers();
        await MicrowireRegression();
        await Polling();
    }

    private static async Task MicrowireRegression()
    {
        var profile = (MicrowireProfile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MicrowireProfile));
        typeof(MicrowireProfile).GetField("<CanWrite>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(profile, true);
        typeof(MicrowireProfile).GetField("<Protocol>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(profile, new FlashProgrammer.Chips.MicrowireChipProtocol(6, 16, 1, 500, 100));
        await (Task)typeof(SerialEepromChecks).GetMethod("CheckMicrowireAsync", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [profile])!;
    }

    private static async Task Adapters()
    {
        var addressing = (I2cEepromReadProfile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(I2cEepromReadProfile));
        Set(addressing, "CapacityBytes", 256L); Set(addressing, "BaseAddress7Bit", (byte)0x50);
        Set(addressing, "WordAddressBytes", 1); Set(addressing, "WordAddressBits", 8); Set(addressing, "PinAddressBits", 3);
        Set(addressing, "Speed", I2cSpeed.KHz100);
        var i2cProfile = (I2cEepromProgramProfile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(I2cEepromProgramProfile));
        typeof(I2cEepromProgramProfile).GetField("addressing", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(i2cProfile, addressing);
        Set(i2cProfile, "PageBytes", 16L); Set(i2cProfile, "WriteCycleTimeoutMs", 20);
        var i2c = new I2c();
        byte[] before = (byte[])i2c.Memory.Data.Clone();
        EepromGeometry geometry = await EepromDetection.DetectI2cActiveAsync(i2cProfile, 0, i2c, i2c, (_, _) => Task.CompletedTask, true);
        Check(geometry.CapacityBytes == 128 && geometry.PageBytes == 8 && before.AsSpan().SequenceEqual(i2c.Memory.Data), "I2C active adapter uses selected addressing and restores bytes");
        Check(i2c.Probes > i2c.Memory.Writes, "I2C active adapter ACK-polls each write");
        var spiProfile = (SpiEepromProfile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SpiEepromProfile));
        Set(spiProfile, "CanWrite", true); Set(spiProfile, "ClockIndex", (byte)4);
        Set(spiProfile, "Protocol", new FlashProgrammer.Chips.SpiEepromChipProtocol(2, 3, 2, 5, 6, 4, 1, 2, 12, 1, 128, 20));
        var spi = new Spi { Memory = new Eeprom(16384, 32) };
        before = (byte[])spi.Memory.Data.Clone();
        geometry = await EepromDetection.DetectSpiActiveAsync(spiProfile, spi, (_, _) => Task.CompletedTask, true);
        Check(geometry.CapacityBytes == 16384 && geometry.PageBytes == 32 && before.AsSpan().SequenceEqual(spi.Memory.Data), "SPI active adapter detects and restores memory");
        Check(spi.Status == 0 && spi.Commands.All(command => command[0] is 2 or 3 or 4 or 5 or 6), "SPI active adapter clears WEL without status writes");
        var protectedSpi = new Spi { Memory = new Eeprom(16384, 32), Status = 12 };
        await Expect<Exception>(() => EepromDetection.DetectSpiActiveAsync(spiProfile, protectedSpi, (_, _) => Task.CompletedTask, true));
        Check(protectedSpi.Memory.Writes == 0, "SPI protection prevents array modification");

        static void Set(object value, string property, object data) => value.GetType().GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(value, data);
    }

    private static async Task Geometry()
    {
        foreach ((int capacity, int page, int unit) in new[] { (128, 8, 1), (512, 16, 1), (32768, 64, 1), (64, 2, 2) })
        {
            var memory = new Eeprom(capacity, page);
            byte[] before = (byte[])memory.Data.Clone();
            bool backedUp = false;
            EepromGeometry result = await EepromDetection.DetectActiveAsync(capacity * 2, unit, Math.Max(page, 32),
                memory.Read, memory.Write, (bytes, _) => { Check(bytes.AsSpan().SequenceEqual(before.AsSpan(0, bytes.Length)), "backup precedes mutation"); backedUp = true; return Task.CompletedTask; }, true);
            Check(backedUp && result.CapacityBytes == capacity && result.PageBytes == page, "active detection returns capacity and page wrap");
            Check(memory.Data.AsSpan().SequenceEqual(before), "successful detection restores every byte");
        }
        var full = new Eeprom(256, 16);
        EepromGeometry bounded = await EepromDetection.DetectActiveAsync(256, 1, 32, full.Read, full.Write, (_, _) => Task.CompletedTask, true);
        Check(bounded.CapacityBytes is null && bounded.MinimumCapacityBytes == 256, "unobserved wrap returns a lower bound");
        Check(!bounded.PageSizeIsLowerBound, "observed page wrap gives an exact page size");
        var largerPage = new Eeprom(256, 64);
        EepromGeometry pageBound = await EepromDetection.DetectActiveAsync(256, 1, 32, largerPage.Read, largerPage.Write, (_, _) => Task.CompletedTask, true);
        Check(pageBound.PageBytes == 32 && pageBound.PageSizeIsLowerBound, "unobserved page wrap returns a page-size lower bound");
        foreach (string fault in new[] { "cancel", "transport", "protected" })
        {
            using var cancellation = new CancellationTokenSource();
            var memory = new Eeprom(128, 8) { Cancellation = cancellation, Fault = fault };
            byte[] before = (byte[])memory.Data.Clone();
            await Expect<Exception>(() => EepromDetection.DetectActiveAsync(256, 1, 32, memory.Read, memory.Write,
                (_, _) => Task.CompletedTask, true, cancellation.Token));
            Check(memory.Data.AsSpan().SequenceEqual(before), "failure or cancellation restores original bytes");
            Check(fault == "protected" || memory.UncancelledWrites > 1, "restoration ignores cancelled application work");
        }
        var untouched = new Eeprom(128, 8);
        await Expect<InvalidOperationException>(() => EepromDetection.DetectActiveAsync(256, 1, 32, untouched.Read, untouched.Write,
            (_, _) => Task.CompletedTask, false));
        await Expect<IOException>(() => EepromDetection.DetectActiveAsync(256, 1, 32, untouched.Read, untouched.Write,
            (_, _) => throw new IOException("backup unavailable"), true));
        Check(untouched.Writes == 0, "confirmation and successful backup are required before writing");
        await Expect<IOException>(() => EepromDetection.DetectActiveAsync(256, 1, 32,
            (_, count, _) => Task.FromResult(new byte[count - 1]), untouched.Write, (_, _) => Task.CompletedTask, true));
        Check(untouched.Writes == 0, "short initial read cannot reach writes");
        var restoration = new Eeprom(128, 8) { Fault = "restore" };
        await Expect<IOException>(() => EepromDetection.DetectActiveAsync(256, 1, 32, restoration.Read, restoration.Write,
            (_, _) => Task.CompletedTask, true));
    }

    private static async Task Passive()
    {
        var bus = new Probe();
        byte[] addresses = await EepromDetection.DetectI2cAsync(bus);
        Check(addresses.SequenceEqual(new byte[] { 0x50, 0x54 }) && bus.Addresses.SequenceEqual(Enumerable.Range(0x50, 8).Select(value => (byte)value)), "I2C detection checks only EEPROM addresses");
        foreach (byte original in new byte[] { 0, 2, 0x8C })
        {
            var spi = new Spi { Status = original };
            Check(await EepromDetection.DetectSpiAsync(spi) == original && spi.Status == original, "passive SPI restores the WEL latch");
            Check(spi.Commands.All(command => command[0] is 4 or 5 or 6), "passive SPI never writes array data or status registers");
        }
        var stuck = new Spi { IgnoreEnable = true };
        await Expect<IOException>(() => EepromDetection.DetectSpiAsync(stuck));
        Check(stuck.Status == 0, "failed WEL detection restores disabled writes");
        using var cancellation = new CancellationTokenSource();
        var cancelled = new Spi { AfterEnable = cancellation.Cancel };
        await Expect<OperationCanceledException>(() => EepromDetection.DetectSpiAsync(cancelled, cancellation.Token));
        Check(cancelled.Status == 0, "cancelled passive SPI restores WEL");
        foreach (int bits in new[] { 4, 6, 9, 12 })
        {
            var gpio = new Gpio { MicrowireAddressBits = bits };
            Check(await MicrowireProgrammer.DetectAddressBitsAsync(new(0, 1, 2, 3), gpio) == bits, "Microwire dummy-zero position determines address bits");
            Check(gpio.Direction == 0x80 && gpio.Data == 0x80, "Microwire restores GPIO state");
            Check(gpio.Commands.All(command => command == 6), "Microwire passive detection only sends READ");
        }
        foreach (var gpio in new[]
        {
            new Gpio { MicrowireAddressBits = 6, Signals = new(Enumerable.Repeat(true, 64)) },
            new Gpio { MicrowireAddressBits = 6, Signals = new([false]) },
            new Gpio { MicrowireAddressBits = 3 },
            new Gpio { MicrowireAddressBits = 13 },
            new Gpio { MicrowireAddressBits = 6, Signals = new(new[] { 6, 7, 6 }
                .SelectMany(bits => Enumerable.Repeat(true, bits + 1).Append(false))) }
        })
        {
            await Expect<IOException>(() => MicrowireProgrammer.DetectAddressBitsAsync(new(0, 1, 2, 3), gpio));
            Check(gpio.Direction == 0x80 && gpio.Data == 0x80, "Microwire detection failure restores GPIO state");
            Check(gpio.Commands.All(command => command == 6), "failed Microwire detection only sends READ");
        }
    }

    private static async Task Controllers()
    {
        var kb = new Spi { Kb = true };
        Check((await ControllerDetection.DetectKb90Async(kb)).SequenceEqual(new byte[] { 0x90, 0x10 }), "KB90 reads FF1E and FF1F after FEAD setup");
        Check(kb.Commands[0].SequenceEqual(new byte[] { 0x40, 0, 0xFE, 0xAD, 8 }), "KB90 debug-register command");
        var avr = new Gpio { Responses = new Queue<byte>(new byte[] { 0, 0, 0x53, 0, 0, 0, 0, 0x1E, 0, 0, 0, 0x95, 0, 0, 0, 0x0F }) };
        Check((await ControllerDetection.DetectGpioAsync(true, new(0, 1, 2, 3), avr)).SequenceEqual(new byte[] { 0x1E, 0x95, 0x0F }), "AVR reads its three-byte signature");
        Check(avr.Sent.SequenceEqual(new byte[] { 0xAC, 0x53, 0, 0, 0x30, 0, 0, 0, 0x30, 0, 1, 0, 0x30, 0, 2, 0 }), "AVR sends only enable and signature commands");
        Check(avr.Direction == 0x80 && avr.Data == 0x80, "AVR restores GPIO state");
        var n76 = new Gpio { Icp = true, Responses = new Queue<byte>(new byte[] { 0xDA, 0x50, 0xFF }) };
        Check((await ControllerDetection.DetectGpioAsync(false, new(0, 1, 2, 3), n76)).SequenceEqual(new byte[] { 0xDA, 0x50, 0xFF }), "N76E reads three ICP registers");
        Check(n76.Direction == 0x80 && n76.Data == 0x80 && n76.IcpWriteClocks == 24 + 3 * 24 + 24 && n76.ClocksWhileResetHigh == 0,
            "N76E commands hold RESET low and restore GPIO state");
        var bad = new Gpio();
        await Expect<IOException>(() => ControllerDetection.DetectGpioAsync(true, new(0, 1, 2, 3), bad));
        Check(bad.Direction == 0x80 && bad.Data == 0x80, "invalid signature restores GPIO state");
    }

    private static void Cache()
    {
        Type type = typeof(Ch347Device).Assembly.GetType("FlashProgrammer.Devices.SpiConfigurationCache")!;
        object cache = Activator.CreateInstance(type)!;
        MethodInfo apply = type.GetMethod("Apply")!, invalidate = type.GetMethod("Invalidate")!;
        int setups = 0;
        void Apply(uint index, SpiDebugSettings settings) => apply.Invoke(cache, [index, settings, (Action)(() => setups++)]);
        for (int page = 0; page < 100; page++) Apply(0, new(Clock: 1));
        Check(setups == 1, "one hundred commands with unchanged settings initialize once");
        Apply(0, new(Clock: 2)); Apply(1, new(Clock: 2)); Apply(1, new(Clock: 2, ActiveHigh: true));
        invalidate.Invoke(cache, null); Apply(1, new(Clock: 2, ActiveHigh: true));
        Check(setups == 5, "settings, device and invalidation require initialization");
        try { apply.Invoke(cache, [0u, new SpiDebugSettings(), (Action)(() => throw new IOException())]); }
        catch (TargetInvocationException error) when (error.InnerException is IOException) { }
        Apply(0, new()); Check(setups == 6, "failed initialization is retried");
    }

    private static async Task Polling()
    {
        // Exercise the actual readiness loop without loading a catalog or vendor library.
        var profile = (NorProgramProfile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NorProgramProfile));
        typeof(NorProgramProfile).GetField("<BusyMask>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(profile, (byte)1);
        int polls = 0;
        NorSpiTransaction transaction = (_, _, _) => Task.FromResult(new byte[] { ++polls < 3 ? (byte)1 : (byte)0 });
        var wait = typeof(NorProgrammer).GetMethod("WaitUntilReadyAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        await (Task)wait.Invoke(null, [profile, transaction, 1000, CancellationToken.None])!;
        Check(polls == 3, "readiness polling stops immediately when BUSY clears");
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Expect<OperationCanceledException>(async () => await (Task)wait.Invoke(null, [profile, transaction, 1000, cancellation.Token])!);
        Check(polls == 3, "cancelled readiness polling sends no commands");
    }

    private sealed class Eeprom(int capacity, int page)
    {
        public byte[] Data { get; } = Enumerable.Range(0, capacity).Select(value => (byte)(value * 37 + 13)).ToArray();
        public string? Fault { get; init; }
        public CancellationTokenSource? Cancellation { get; init; }
        public int Writes { get; private set; }
        public int UncancelledWrites { get; private set; }
        public Task<byte[]> Read(long address, int count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Enumerable.Range(0, count).Select(index => Data[(int)((address + index) % capacity)]).ToArray());
        }
        public Task Write(long address, byte[] bytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Writes++;
            if (!token.CanBeCanceled) UncancelledWrites++;
            if (Fault == "restore" && Writes > 3) throw new IOException("restoration transport failed");
            if (Fault != "protected")
                for (int index = 0; index < bytes.Length; index++) Data[(int)((address / page * page + (address % page + index) % page) % capacity)] = bytes[index];
            if (Writes == 1)
            {
                if (Fault == "cancel") Cancellation!.Cancel();
                if (Fault == "transport") throw new IOException("write completion unknown");
            }
            return Task.CompletedTask;
        }
    }

    private sealed class Probe : IProgrammerI2cAddressProbe
    {
        public bool CanProbeI2cAddress => true;
        public List<byte> Addresses { get; } = [];
        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); Addresses.Add(address); return Task.FromResult(address is 0x50 or 0x54); }
    }

    private sealed class Spi : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public byte Status { get; set; }
        public bool IgnoreEnable { get; init; }
        public bool Kb { get; init; }
        public Eeprom? Memory { get; init; }
        public Action? AfterEnable { get; init; }
        public List<byte[]> Commands { get; } = [];
        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength, SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Commands.Add((byte[])output.Clone());
            if (Memory is not null && output[0] is 2 or 3)
            {
                int address = (output[1] << 8) | output[2];
                if (output[0] == 3) return Memory.Read(address, inputLength, token);
                Check((Status & 2) != 0 && (Status & 12) == 0, "SPI array write requires WEL and no protection");
                Status &= 0xFD;
                return Write();
                async Task<byte[]> Write() { await Memory.Write(address, output[3..], token); return []; }
            }
            if (Kb && output[0] == 0x40) return Task.FromResult(Array.Empty<byte>());
            if (Kb && output[0] == 0x30)
            { byte[] response = new byte[inputLength]; response[4] = 0x50; response[5] = output[3] == 0x1E ? (byte)0x90 : (byte)0x10; return Task.FromResult(response); }
            if (output[0] == 6) { if (!IgnoreEnable) Status |= 2; AfterEnable?.Invoke(); }
            else if (output[0] == 4) Status &= 0xFD;
            else Check(output[0] == 5, "unexpected SPI detection command");
            return Task.FromResult(inputLength == 0 ? Array.Empty<byte>() : new[] { Status });
        }
    }

    private sealed class I2c : IProgrammerI2cDebugger, IProgrammerI2cAddressProbe
    {
        public bool CanDebugI2c => true;
        public bool CanProbeI2cAddress => true;
        public Eeprom Memory { get; } = new(128, 8);
        public int Probes { get; private set; }
        private bool busy;
        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default) => throw new InvalidOperationException();
        public Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        { Check(address == 0x50 && !busy, "I2C writes use selected slave and wait for readiness"); busy = true; return Memory.Write(payload[0], payload[1..], token); }
        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        { Check(address == 0x50 && !busy && registerAddress.Length == 1, "I2C reads use the selected address width"); return Memory.Read(registerAddress[0], length, token); }
        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); Probes++; bool ready = !busy; busy = false; return Task.FromResult(ready); }
    }

    private sealed class Gpio : IProgrammerGpioDebugger, IProgrammerGpioTransaction
    {
        public bool CanDebugGpio => true;
        public bool CanTransactGpio => true;
        public int MicrowireAddressBits { get; init; }
        public Queue<bool>? Signals { get; init; }
        public bool Icp { get; init; }
        public Queue<byte> Responses { get; init; } = new();
        public byte Direction { get; private set; } = 0x80;
        public byte Data { get; private set; } = 0x80;
        public List<byte> Sent { get; } = [];
        public List<int> Commands { get; } = [];
        public int IcpWriteClocks { get; private set; }
        public int ClocksWhileResetHigh { get; private set; }
        private bool inside, clock, cs;
        private int bits, command, responseBit;
        private byte sent, response;
        public async Task<T> ExecuteGpioTransactionAsync<T>(Func<IProgrammerGpioDebugger, CancellationToken, Task<T>> operation, CancellationToken token = default)
        { Check(!inside, "exclusive GPIO callback"); inside = true; try { return await operation(this, token); } finally { inside = false; } }
        public Task<GpioState> ReadGpioAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Check(inside, "GPIO reads remain exclusive");
            if (Direction == 0x80) return Task.FromResult(new GpioState(Direction, Data));
            bool signal = Signals is not null ? Signals.Dequeue() :
                MicrowireAddressBits != 0 ? bits < MicrowireAddressBits + 3 : (response & (1 << (7 - responseBit++))) != 0;
            if (responseBit == 8) responseBit = 0;
            int pin = Icp ? 2 : 3;
            return Task.FromResult(new GpioState(Direction, (byte)((Data & ~(1 << pin)) | (signal ? 1 << pin : 0))));
        }
        public Task SetGpioAsync(byte enableMask, byte outputMask, byte dataMask, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Check(inside, "GPIO writes remain exclusive");
            bool nextClock = (dataMask & 2) != 0, nextCs = (dataMask & 1) != 0;
            if (MicrowireAddressBits != 0 && !cs && nextCs) { bits = 0; command = 0; }
            if (!clock && nextClock)
            {
                if (MicrowireAddressBits != 0)
                { bits++; if (bits <= 3) command = (command << 1) | ((dataMask >> 2) & 1); if (bits == 3) Commands.Add(command); }
                else if (Icp)
                {
                    if (nextCs) ClocksWhileResetHigh++;
                    if ((outputMask & 4) != 0) IcpWriteClocks++;
                    else if (responseBit == 0) response = Responses.Count > 0 ? Responses.Dequeue() : (byte)0;
                }
                else
                {
                    if (bits % 8 == 0) response = Responses.Count > 0 ? Responses.Dequeue() : (byte)0;
                    sent = (byte)((sent << 1) | ((dataMask >> 2) & 1));
                    if (++bits % 8 == 0) Sent.Add(sent);
                }
            }
            clock = nextClock; cs = nextCs;
            Direction = (byte)((Direction & ~enableMask) | (outputMask & enableMask));
            Data = (byte)((Data & ~enableMask) | (dataMask & enableMask));
            return Task.CompletedTask;
        }
    }

    private static async Task Expect<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new InvalidOperationException($"Expected {typeof(T).Name}."); }
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("Detection check failed: " + message); }
}
