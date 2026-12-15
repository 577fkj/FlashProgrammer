using System.IO;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

internal static class ControllerFeatureChecks
{
    internal sealed class Backend : IProgrammerBackend, IProgrammerControllerAccess, IProgrammerFrequencies, IProgrammerI2cAddressProbe, IProgrammerI2cDebugger
    {
        public string Id => "controller-test";
        public string DisplayName => "Controller test";
        public ProgrammerConnection? Connection { get; set; }
        public ChipEntry? Chip { get; set; }
        private AvrMemory? avr;
        private N76Memory? mcu;
        private ChipEntry? active;
        public bool CanAccessAvr => Connection is not null;
        public bool CanAccessMcu => Connection is not null;
        public IReadOnlyList<ProgrammerFrequency> SpiFrequencies => [new(468750, 7), new(937500, 6), new(1875000, 5)];
        public IReadOnlyList<ProgrammerFrequency> I2cFrequencies => [];
        public byte LastClock;
        public bool CanProbeI2cAddress => Connection is not null;
        public List<byte> ProbedAddresses { get; } = [];
        public bool Ack = true;
        public int Scans;
        public bool CanDebugI2c => Connection is not null;
        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            Scans++;
            throw new InvalidOperationException("Configured address must not trigger scanning.");
        }
        public Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default) => throw new NotSupportedException();
        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default) => throw new NotSupportedException();
        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            ProbedAddresses.Add(address);
            return Task.FromResult(Ack);
        }
        public async Task<T> ExecuteAvrAsync<T>(byte clock, Func<AvrIspSession, CancellationToken, Task<T>> operation, CancellationToken token = default)
        {
            if (active != Chip) { active = Chip; avr = new(Chip!); }
            LastClock = clock;
            return await Task.Run(() => operation(avr!.Session, token), token);
        }
        public async Task<T> ExecuteMcuAsync<T>(Func<N76IcpSession, CancellationToken, Task<T>> operation, CancellationToken token = default)
        {
            if (active != Chip) { active = Chip; mcu = new(Chip!); }
            return await Task.Run(() => operation(mcu!.Session, token), token);
        }
        public Task<ProgrammerScanResult> ScanAsync(CancellationToken token = default) => Task.FromResult(new ProgrammerScanResult([], []));
        public Task<ProgrammerConnection> ConnectAsync(ProgrammerDevice device, CancellationToken token = default) => throw new NotSupportedException();
        public Task DisconnectAsync(CancellationToken token = default) { Connection = null; return Task.CompletedTask; }
        public Task<string> DiagnoseAsync(CancellationToken token = default) => Task.FromResult("Controller test");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal static async Task RunAsync(ChipCatalog catalog, Action<bool, string> check)
    {
        ChipEntry eeprom = catalog.Chips.First(c => c.Bus == "I2C_EEPROM" && c.I2cOptions?.ByteReadWrite == true && c.I2cEepromProtocol!.PinAddressBits > 0);
        var read = I2cEepromReadProfile.FromCatalog(catalog, eeprom, byteReadWrite: true);
        var write = I2cEepromProgramProfile.FromCatalog(catalog, eeprom, byteReadWrite: true);
        var i2c = new I2cMemory(read.WordAddressBytes);
        byte[] data = [0x12, 0x34, 0x56, 0x78];
        await I2cEepromProgrammer.ProgramAsync(write, 0, 0, new MemoryStream(data), 0, data.Length, i2c, i2c);
        check(i2c.Writes.Count == 4 && i2c.Writes.All(w => w.Payload.Length == read.WordAddressBytes + 1), "Byte R/W writes one byte per transaction");
        using var received = new MemoryStream();
        await I2cEepromReader.ReadAsync(read, 0, 0, 4, received, i2c);
        check(received.ToArray().SequenceEqual(data) && i2c.ReadLengths.All(n => n == 1), "Byte R/W applies to reading and verification");
        check(read.GetAddressPins(read.GetDeviceAddress(0, 1)) == 1, "manual I2C address maps to address pins");
        check(Throws<ArgumentOutOfRangeException>(() => read.GetAddressPins(0x60)), "manual I2C rejects fixed-address mismatch");
        ChipEntry banked = catalog.SelectableChips.First(c => c.I2cOptions is not null && c.I2cEepromProtocol?.BankAddressBits > 0);
        var bankProfile = I2cEepromReadProfile.FromCatalog(catalog, banked);
        foreach (ChipEntry chip in catalog.SelectableChips.Where(c => c.I2cOptions?.ByteReadWrite == true))
            check(I2cEepromProgramProfile.FromCatalog(catalog, chip, byteReadWrite: true).ByteReadWrite, "configured I2C model permits Byte R/W: " + chip.Model);
        check(Throws<ArgumentOutOfRangeException>(() => bankProfile.GetAddressPins(bankProfile.GetDeviceAddress(bankProfile.BankWindowBytes, 0))), "manual I2C rejects a bank address");
        foreach (ChipEntry chip in catalog.SelectableChips.Where(c => c.I2cOptions?.Address == true))
        {
            I2cEepromChipProtocol protocol = chip.I2cEepromProtocol!;
            int pinShift = protocol.BankBitsLow ? protocol.BankAddressBits : 0;
            byte selected = (byte)(0x60 | (((1 << protocol.PinAddressBits) - 1) << pinShift));
            var mappedRead = I2cEepromReadProfile.FromCatalog(catalog, chip, deviceAddress7Bit: selected);
            var mappedWrite = I2cEepromProgramProfile.FromCatalog(catalog, chip, deviceAddress7Bit: selected);
            byte pins = mappedRead.GetAddressPins(selected);
            check(mappedRead.GetDeviceAddress(0, pins) == selected && mappedWrite.GetDeviceAddress(0, pins) == selected, "configured address applies to reading and writing: " + chip.Model);
            var bus = new I2cMemory(mappedRead.WordAddressBytes);
            long start = protocol.BankAddressBits > 0 ? mappedRead.BankWindowBytes - 1 : 0;
            using var source = new MemoryStream(data);
            await I2cEepromProgrammer.ProgramAsync(mappedWrite, pins, start, source, 0, data.Length, bus, bus);
            using var result = new MemoryStream();
            await I2cEepromReader.ReadAsync(mappedRead, pins, start, data.Length, result, bus);
            byte[] targets = Enumerable.Range(0, data.Length).Select(i => mappedRead.GetDeviceAddress(start + i, pins)).Distinct().ToArray();
            check(result.ToArray().SequenceEqual(data) && bus.Writes.Select(w => w.Address).Distinct().SequenceEqual(targets) &&
                bus.ReadAddresses.Distinct().SequenceEqual(targets) && bus.ProbedAddresses.Distinct().SequenceEqual(targets), "configured targets used for writes, ACK polling, verification and reads: " + chip.Model);
            if (protocol.BankAddressBits > 0)
            {
                int shift = protocol.BankBitsLow ? 0 : protocol.PinAddressBits;
                check(mappedRead.GetDeviceAddress(mappedRead.BankWindowBytes, pins) == (selected | (1 << shift)) &&
                    mappedWrite.GetDeviceAddress(mappedWrite.BankWindowBytes, pins) == (selected | (1 << shift)), "configured address preserves bank and pin mapping: " + chip.Model);
                check(Throws<ArgumentOutOfRangeException>(() => I2cEepromReadProfile.FromCatalog(catalog, chip, deviceAddress7Bit: (byte)(selected | (1 << shift)))), "configured address requires bank zero: " + chip.Model);
            }
        }
        check(Throws<NotSupportedException>(() => I2cEepromReadProfile.FromCatalog(catalog, eeprom, deviceAddress7Bit: 0x00)) &&
            Throws<NotSupportedException>(() => I2cEepromReadProfile.FromCatalog(catalog, eeprom, deviceAddress7Bit: 0x78)), "configured address rejects reserved bus addresses");
        ChipEntry permanent = catalog.SelectableChips.First(c => c.Model == "AT34C02");
        ChipEntry spd = catalog.SelectableChips.First(c => c.Model == "AT34C04");
        int before = i2c.Writes.Count;
        check(await ThrowsAsync<NotSupportedException>(() => I2cSpdProtection.ClearAsync(permanent, true, i2c)) &&
            i2c.Writes.Count == before, "AT34C02 must never receive a protection command");
        check(await ThrowsAsync<InvalidOperationException>(() => I2cSpdProtection.ClearAsync(spd, false, i2c)) && i2c.Writes.Count == before, "SPD requires adapter voltage confirmation before transfer");
        await I2cSpdProtection.ClearAsync(spd, true, i2c);
        check(i2c.Writes.Last() is { Address: 0x33, Payload: [0xFF, 0xFF] }, "SPD uses Neo clear-protection address and payload");
        check(await ThrowsAsync<NotSupportedException>(() => I2cSpdProtection.ClearAsync(eeprom, true, i2c)), "ordinary EEPROM does not expose SPD protection");

        ChipEntry avr = catalog.SelectableChips.First(c => c.Model == "ATtiny13");
        var isp = new AvrMemory(avr);
        byte[] image = Enumerable.Range(0, avr.AvrOptions!.EepromBytes).Select(i => (byte)i).ToArray();
        await AvrProgrammer.WriteEepromAsync(avr, isp.Session, image);
        check((await AvrProgrammer.ReadEepromAsync(avr, isp.Session)).SequenceEqual(image), "AVR EEPROM byte programming and readback");
        check(isp.Commands.Any(c => c[0] == 0xC0) && isp.Commands.Any(c => c[0] == 0xA0), "AVR EEPROM command framing");
        byte[] fuses = await AvrProgrammer.ReadRegistersAsync(avr, isp.Session);
        int low = avr.AvrOptions.Registers.Select((r, i) => (r, i)).First(x => x.r.Name == "low").i;
        byte[] desired = (byte[])fuses.Clone(); desired[low] ^= 1;
        await AvrProgrammer.WriteRegistersAsync(avr, isp.Session, fuses, desired);
        check((await AvrProgrammer.ReadRegistersAsync(avr, isp.Session)).SequenceEqual(desired) && isp.Commands.Any(c => c[0] == 0xAC && c[1] == 0xA0), "AVR configured fuse write and verification");
        int commands = isp.Commands.Count;
        check(await ThrowsAsync<IOException>(() => AvrProgrammer.WriteRegistersAsync(avr, isp.Session, fuses, desired)) && isp.Commands.Skip(commands).All(c => c[0] != 0xAC), "AVR rejects stale fuse snapshot before writing");
        ChipEntry lockChip = catalog.SelectableChips.First(c => c.Model == "AT90S4433");
        var lockIsp = new AvrMemory(lockChip);
        fuses = await AvrProgrammer.ReadRegistersAsync(lockChip, lockIsp.Session); desired = (byte[])fuses.Clone(); desired[0] ^= 2;
        check(await ThrowsAsync<InvalidOperationException>(() => AvrProgrammer.WriteRegistersAsync(lockChip, lockIsp.Session, fuses, desired)), "AVR lock register remains read-only");
        var wrongAvr = isp.Session with { Signature = new byte[] { 0x1E, 0, 0 } };
        commands = isp.Commands.Count;
        check(await ThrowsAsync<IOException>(() => AvrProgrammer.ReadEepromAsync(avr, wrongAvr)) && isp.Commands.Count == commands, "AVR rejects wrong signature without EEPROM access");
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel(); commands = isp.Commands.Count;
            check(await ThrowsAsync<OperationCanceledException>(() => AvrProgrammer.WriteEepromAsync(avr, isp.Session, image, token: cancellation.Token)) && isp.Commands.Count == commands,
                "AVR cancellation prevents writes");
        }
        ChipEntry mega = catalog.SelectableChips.First(c => c.Model == "ATmega328P");
        check(mega.AvrOptions is { EepromBytes: 1024, EepromPageBytes: 4 } && mega.AvrOptions.Registers.Count == 4, "exact AVR geometry and register definitions imported");

        ChipEntry mcu = catalog.SelectableChips.First(c => c.Model == "N76E003");
        var icp = new N76Memory(mcu);
        byte[] config = await N76Programmer.ReadConfigAsync(mcu, icp.Session);
        var layout = N76Programmer.Layout(mcu, config);
        check(layout == new N76MemoryLayout(17408, 1024), "N76E partition follows CONFIG1");
        byte[] ldrom = Enumerable.Range(0, 1024).Select(i => (byte)(i * 3)).ToArray();
        Array.Fill(icp.Code, (byte)0xA5, 0, layout.ApromBytes);
        await N76Programmer.WriteMemoryAsync(mcu, icp.Session, true, ldrom);
        check((await N76Programmer.ReadMemoryAsync(mcu, icp.Session, true)).SequenceEqual(ldrom) && icp.Code.Take(layout.ApromBytes).All(b => b == 0xA5), "LDROM write preserves APROM and verifies physical addresses");
        check(N76Programmer.AddressCommand(0x1234, 0x21).SequenceEqual(new byte[] { 4, 0x8D, 0x21 }) && N76Programmer.AddressCommand(0x1000, 0).SequenceEqual(new byte[] { 4, 0, 0 }), "N76E 24-bit address framing matches Neo");
        check(await ThrowsAsync<ArgumentException>(() => N76Programmer.WriteMemoryAsync(mcu, icp.Session, true, new byte[1023])), "N76E rejects partition length mismatch before erase");
        byte[] aprom = Enumerable.Repeat((byte)0x69, layout.ApromBytes).ToArray();
        await N76Programmer.WriteMemoryAsync(mcu, icp.Session, false, aprom);
        check((await N76Programmer.ReadMemoryAsync(mcu, icp.Session, false)).SequenceEqual(aprom) && icp.Code.Skip(layout.ApromBytes).SequenceEqual(ldrom), "APROM programming preserves LDROM");
        byte[] updated = config.Take(5).ToArray(); updated[0] ^= 0x20;
        await N76Programmer.WriteConfigAsync(mcu, icp.Session, config, updated);
        check(icp.Config.Take(5).SequenceEqual(updated) && icp.Config.Skip(5).SequenceEqual(config.Skip(5)) && icp.Restarts == 1, "N76E config preserves reserved bytes and restarts after erase");
        config = await N76Programmer.ReadConfigAsync(mcu, icp.Session);
        updated = config.Take(5).ToArray(); updated[3] ^= 1;
        int erases = icp.Erases;
        check(await ThrowsAsync<InvalidOperationException>(() => N76Programmer.WriteConfigAsync(mcu, icp.Session, config, updated)) && icp.Erases == erases, "N76E reserved configuration bits reject writes before erase");
        byte[] stale = (byte[])config.Clone(); stale[0] ^= 1;
        check(await ThrowsAsync<IOException>(() => N76Programmer.WriteConfigAsync(mcu, icp.Session, stale, config.Take(5).ToArray())), "N76E stale config rejected");
        for (int value = 0; value < 8; value++)
        {
            config[1] = (byte)value;
            int expectedLdrom = value switch { 7 => 0, 6 => 1024, 5 => 2048, 4 => 3072, _ => 4096 };
            check(N76Programmer.Layout(mcu, config).LdromBytes == expectedLdrom, "N76E LDROM encoding " + value);
        }
        var wrongMcu = icp.Session with { Signature = new byte[] { 0xDA, 0x50, 0x21 } };
        check(await ThrowsAsync<IOException>(() => N76Programmer.ReadConfigAsync(mcu, wrongMcu)), "N76E rejects wrong device ID");
        ChipEntry lockedMcu = catalog.SelectableChips.First(c => c.Model == "N76E003_locked");
        check(lockedMcu.McuOptions is null && await ThrowsAsync<IOException>(() => N76Programmer.ReadConfigAsync(lockedMcu, icp.Session with { Signature = Convert.FromHexString("FF5036") })), "locked N76E has no configured memory or config access");
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel(); erases = icp.Erases;
            check(await ThrowsAsync<OperationCanceledException>(() => N76Programmer.WriteMemoryAsync(mcu, icp.Session, true, ldrom, token: cancellation.Token)) && erases == icp.Erases, "N76E canceled write does not erase");
        }
        var gpio = new IcpGpio();
        N76IcpSession? escaped = null;
        check(await ThrowsAsync<IOException>(() => ControllerDetection.DetectGpioAsync(false, new(2, 0, 1, 3), gpio,
            operation: (s, _) => { escaped = s; throw new IOException("test transfer failure"); })), "N76E callback failures propagate");
        check(gpio.Last == (7, 5, 4), "N76E GPIO direction and levels restored after failure");
        check(escaped is not null && Throws<ObjectDisposedException>(() => escaped.Send([0], CancellationToken.None)), "N76E scoped transport expires before cleanup completes");
        using (var cancellation = new CancellationTokenSource())
        {
            var canceledIcp = new N76Memory(mcu);
            var session = canceledIcp.Session;
            var cancelAtErase = session with
            {
                Send = async (frame, token) =>
                {
                    await session.Send(frame, token);
                    if (frame is [0xC0, 0, 0x22]) cancellation.Cancel();
                }
            };
            byte[] beforeConfig = await N76Programmer.ReadConfigAsync(mcu, session);
            byte[] nextConfig = beforeConfig.Take(5).ToArray(); nextConfig[0] ^= 0x20;
            check(await ThrowsAsync<OperationCanceledException>(() => N76Programmer.WriteConfigAsync(mcu, cancelAtErase, beforeConfig, nextConfig, cancellation.Token)) &&
                canceledIcp.Config.Take(5).SequenceEqual(nextConfig) && canceledIcp.Config.Skip(5).SequenceEqual(beforeConfig.Skip(5)),
                "N76E cancellation during config erase completes restoration and verification");
        }
    }

    private static bool Throws<T>(Action action) where T : Exception { try { action(); return false; } catch (T) { return true; } }
    private static async Task<bool> ThrowsAsync<T>(Func<Task> action) where T : Exception { try { await action(); return false; } catch (T) { return true; } }

    private sealed class I2cMemory(int width) : IProgrammerI2cDebugger, IProgrammerI2cAddressProbe
    {
        private readonly Dictionary<byte, byte[]> memory = [];
        public List<(byte Address, byte[] Payload)> Writes { get; } = [];
        public List<int> ReadLengths { get; } = [];
        public List<byte> ReadAddresses { get; } = [];
        public List<byte> ProbedAddresses { get; } = [];
        public bool CanDebugI2c => true;
        public bool CanProbeI2cAddress => true;
        public Task<byte[]> ScanI2cAsync(I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default) => Task.FromResult(new byte[] { 0x50 });
        public Task<bool> ProbeI2cAddressAsync(byte address, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); ProbedAddresses.Add(address);
            return Task.FromResult(true);
        }
        public Task WriteI2cAsync(byte address, byte[] payload, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Writes.Add((address, (byte[])payload.Clone()));
            if (address != 0x33) payload.AsSpan(width).CopyTo(Memory(address).AsSpan(Word(payload.AsSpan(0, width))));
            return Task.CompletedTask;
        }
        public Task<byte[]> ReadI2cAsync(byte address, byte[] registerAddress, int length, I2cSpeed speed = I2cSpeed.KHz100, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); ReadLengths.Add(length); ReadAddresses.Add(address);
            return Task.FromResult(Memory(address).AsSpan(Word(registerAddress), length).ToArray());
        }
        private byte[] Memory(byte address)
        {
            if (!memory.TryGetValue(address, out byte[]? bytes)) memory[address] = bytes = new byte[65536];
            return bytes;
        }
        private static int Word(ReadOnlySpan<byte> bytes) { int value = 0; foreach (byte b in bytes) value = (value << 8) | b; return value; }
    }

    private sealed class AvrMemory
    {
        private readonly byte[] memory;
        private readonly Dictionary<string, byte> fuses;
        public List<byte[]> Commands { get; } = [];
        public AvrIspSession Session { get; }
        public AvrMemory(ChipEntry chip)
        {
            memory = new byte[chip.AvrOptions!.EepromBytes];
            fuses = chip.AvrOptions.Registers.ToDictionary(r => r.Name, _ => (byte)0xFF);
            Session = new(Convert.FromHexString(chip.IdText), Transfer);
        }
        private Task<byte[]> Transfer(byte[] command, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Commands.Add((byte[])command.Clone());
            byte value = 0;
            int address = (command[1] << 8) | command[2];
            if (command[0] == 0xC0) memory[address] = command[3];
            else if (command[0] == 0xA0) value = memory[address];
            else if (command[0] == 0xAC) fuses[command[1] switch { 0xA0 => "low", 0xA8 => "high", 0xA4 => "ext", _ => throw new IOException("unexpected fuse write") }] = command[3];
            else value = fuses[(command[0], command[1]) switch { (0x50, 0) => "low", (0x58, 8) => "high", (0x50, 8) => "ext", (0x58, 0) => "lock", _ => throw new IOException("unexpected AVR command") }];
            return Task.FromResult(new byte[] { 0, 0, 0, value });
        }
    }

    private sealed class N76Memory
    {
        public byte[] Config { get; } = [0xFF, 0xFE, 0xFF, 0xFF, 0xFF, 0x19, 0x28, 0x37];
        public byte[] Code { get; }
        public int Erases { get; private set; }
        public int Restarts { get; private set; }
        private byte[]? read;
        private int readOffset, address, mode;
        public N76IcpSession Session { get; }
        public N76Memory(ChipEntry chip)
        {
            Code = Enumerable.Repeat((byte)0xFF, chip.McuOptions!.CodeBytes).ToArray();
            Session = new(Convert.FromHexString(chip.IdText), Send, Read, token => { token.ThrowIfCancellationRequested(); Restarts++; mode = 0; return Task.CompletedTask; });
        }
        private Task Send(byte[] data, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (mode != 0)
            {
                if (mode == 1) { Array.Fill(Code, (byte)0xFF, address, 128); Erases++; }
                if (mode == 2) data.CopyTo(Code, address);
                if (mode == 3) { Array.Fill(Config, (byte)0xFF); Erases++; }
                if (mode == 4) data.CopyTo(Config, 0);
                mode = 0; return Task.CompletedTask;
            }
            if (data.Length != 3) throw new IOException("unexpected ICP frame");
            if (data[0] == 0xC0)
            {
                mode = data[2] switch { 0x22 => 3, 0x21 => 4, _ => 0 };
                if (mode == 0) { read = Config; readOffset = 0; }
            }
            else
            {
                int word = (data[0] << 16) | (data[1] << 8) | data[2]; address = word >> 6;
                mode = (word & 63) switch { 0x22 => 1, 0x21 => 2, 0 => 0, _ => throw new IOException("unexpected ICP opcode") };
                if (mode == 0) { read = Code; readOffset = address; }
            }
            return Task.CompletedTask;
        }
        private Task<byte> Read(CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.FromResult(read![readOffset++]); }
    }

    private sealed class IcpGpio : IProgrammerGpioTransaction, IProgrammerGpioDebugger
    {
        private int reads = -1;
        private readonly byte[] signature = [0xDA, 0x50, 0x36];
        public (byte, byte, byte) Last;
        public bool CanTransactGpio => true;
        public bool CanDebugGpio => true;
        public Task<T> ExecuteGpioTransactionAsync<T>(Func<IProgrammerGpioDebugger, CancellationToken, Task<T>> operation, CancellationToken token = default) => operation(this, token);
        public Task<GpioState> ReadGpioAsync(CancellationToken token = default)
        {
            if (reads++ < 0) return Task.FromResult(new GpioState(0xA5, 0x54));
            int bit = reads - 1;
            return Task.FromResult(new GpioState(0, (byte)(((signature[bit / 8] >> (7 - bit % 8)) & 1) << 1)));
        }
        public Task SetGpioAsync(byte enableMask, byte outputMask, byte dataMask, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); Last = (enableMask, outputMask, dataMask); return Task.CompletedTask; }
    }
}
