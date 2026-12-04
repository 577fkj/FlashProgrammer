using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class SerialEepromChecks
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "serial-eeprom-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "chips.json");
            ChipCatalog catalog = Load(path);
            ChipEntry spiChip = catalog.Chips.Single(c => c.Bus == "SPI_EEPROM"), mwChip = catalog.Chips.Single(c => c.Bus == "MICROWIRE");
            SpiEepromProfile spi = SpiEepromProfile.FromCatalog(catalog, spiChip);
            MicrowireProfile mw = MicrowireProfile.FromCatalog(catalog, mwChip);
            Check(spi.CanWrite && mw.CanWrite && spi.CapacityBytes == 32768 && mw.WordCount == 64,
                "exact profiles expose supported programming operations");
            Expect<ArgumentException>(() => SpiEepromProfile.FromCatalog(Load(path), spiChip));
            Expect<ArgumentException>(() => MicrowireProfile.FromCatalog(Load(path), mwChip));
            Expect<NotSupportedException>(() => SpiEepromProfile.FromCatalog(catalog, mwChip));
            Expect<NotSupportedException>(() => MicrowireProfile.FromCatalog(catalog, spiChip));
            Expect<InvalidDataException>(() => Load(path, r => r["protocolProfiles"]!["mw93lc46b-x16"]!["parameters"]!["wordBits"] = 8));
            Expect<InvalidDataException>(() => Load(path, r => r["protocolProfiles"]!["spi25lc256"]!["parameters"]!["protectionMask"] = "3C"));
            await CheckSpiAsync(spi);
            await CheckSpiProtectionAsync(spi);
            await CheckMicrowireAsync(mw);
            Console.WriteLine("PASS: exact SPI EEPROM/Microwire profiles, full-range reads, page/word rewrite/verify/FF fill, WEL/WIP, GPIO bit framing/exclusion/cleanup, bounds and failure evidence");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static readonly MicrowirePins Pins = new(0, 1, 2, 3);
    private static async Task CheckSpiAsync(SpiEepromProfile profile)
    {
        var sim = new SpiSimulation();
        for (int i = 0; i < sim.Memory.Length; i++) sim.Memory[i] = (byte)(i ^ i >> 8);
        using var output = new MemoryStream();
        Check(await SpiEepromProgrammer.ReadAsync(profile, 0, profile.CapacityBytes, output, sim) == profile.CapacityBytes &&
            output.ToArray().SequenceEqual(sim.Memory) && sim.Reads.All(r => r.Length <= 4093), "SPI EEPROM complete range streams in bounded command/read transactions");
        byte[] rewrite = [0xFF, 0x12, 0x34, 0x56, 0x78];
        using var image = new MemoryStream([0xCC, .. rewrite], writable: false);
        await SpiEepromProgrammer.ProgramAsync(profile, 63, image, 1, rewrite.Length, sim);
        Check(sim.Writes.SequenceEqual(new[] { (63, 1), (64, 4) }) && sim.Memory.AsSpan(63, rewrite.Length).SequenceEqual(rewrite),
            "25LC256 writes split at 64-byte pages and permit EEPROM zero-to-one rewrite");
        using var expected = new MemoryStream(rewrite, writable: false);
        await SpiEepromProgrammer.VerifyAsync(profile, 63, rewrite.Length, expected, 0, sim);
        await ExpectAsync<SerialEepromOperationException>(() => SpiEepromProgrammer.BlankCheckAsync(profile, 64, 1, sim));
        await SpiEepromProgrammer.FillFFAsync(profile, 63, 5, sim);
        await SpiEepromProgrammer.BlankCheckAsync(profile, 63, 5, sim);
        using var tail = new MemoryStream();
        await SpiEepromProgrammer.ReadAsync(profile, 32767, 1, tail, sim);
        int calls = sim.Calls;
        await ExpectAsync<ArgumentOutOfRangeException>(() => SpiEepromProgrammer.ReadAsync(profile, 32767, 2, tail, sim));
        Check(sim.Calls == calls, "SPI capacity overflow fails without access");
        foreach (string fault in new[] { "protected", "wel", "readback", "short", "transport", "busy" })
        {
            var failed = new SpiSimulation { Fault = fault };
            using var source = new MemoryStream([0x12], writable: false);
            SerialEepromOperationException error = await ExpectAsync<SerialEepromOperationException>(() => SpiEepromProgrammer.ProgramAsync(profile, 0, source, 0, 1, failed));
            Check(error.State.CompletedBytes == 0 && error.State.PossiblyChangedBytes == (fault is "protected" or "wel" ? 0 : 1) &&
                failed.Writes.Count <= 1 && failed.DisableCalls == 1, "SPI failure preserves possible modification range and never repeats a page write");
        }
        var cancelled = new SpiSimulation();
        using var cts = new CancellationTokenSource();
        cancelled.AfterWrite = () => cts.Cancel();
        using var cancelledSource = new MemoryStream([0x55], writable: false);
        SerialEepromCanceledException cancellation = await ExpectAsync<SerialEepromCanceledException>(() =>
            SpiEepromProgrammer.ProgramAsync(profile, 0, cancelledSource, 0, 1, cancelled, token: cts.Token));
        Check(cancellation.State.PossiblyChangedBytes == 1 && cancelled.DisableCalls == 1, "SPI cancellation still performs WRDI cleanup");
    }

    private static async Task CheckMicrowireAsync(MicrowireProfile profile)
    {
        var sim = new MicrowireSimulation();
        sim.Memory[0] = 0x1234; sim.Memory[63] = 0xABCD;
        using var output = new MemoryStream();
        Check(await MicrowireProgrammer.ReadAsync(profile, Pins, 0, 128, output, sim) == 128 &&
            output.ToArray()[..2].SequenceEqual(new byte[] { 0x12, 0x34 }) && output.ToArray()[126..].SequenceEqual(new byte[] { 0xAB, 0xCD }) &&
            sim.Transactions == 1 && sim.Commands.Count == 64 && sim.Commands.All(c => c.Opcode == 2),
            "Microwire reads exact 9-bit commands plus dummy-zero and MSB-first data across the entire fixed-x16 array under one exclusive callback");
        Check(sim.Direction == 0x80 && sim.Data == 0x80 && !sim.WriteEnabled, "Microwire restores selected pin direction/levels and leaves unrelated GPIO7 untouched");
        byte[] data = [0xFF, 0xFF, 0x12, 0x34];
        using var image = new MemoryStream(data, writable: false);
        await MicrowireProgrammer.ProgramAsync(profile, Pins, 0, image, 0, data.Length, sim);
        Check(sim.Memory[0] == 0xFFFF && sim.Memory[1] == 0x1234 && !sim.WriteEnabled && sim.WrittenWords.SequenceEqual(new[] { 0, 1 }),
            "Microwire writes complete x16 words, allows zero-to-one and ends with EWDS");
        using var expected = new MemoryStream(data, writable: false);
        await MicrowireProgrammer.VerifyAsync(profile, Pins, 0, data.Length, expected, 0, sim);
        await ExpectAsync<SerialEepromOperationException>(() => MicrowireProgrammer.BlankCheckAsync(profile, Pins, 2, 2, sim));
        await MicrowireProgrammer.FillFFAsync(profile, Pins, 2, 2, sim);
        await MicrowireProgrammer.BlankCheckAsync(profile, Pins, 2, 2, sim);
        int transactions = sim.Transactions;
        await ExpectAsync<ArgumentOutOfRangeException>(() => MicrowireProgrammer.ReadAsync(profile, Pins, 1, 2, output, sim));
        await ExpectAsync<ArgumentOutOfRangeException>(() => MicrowireProgrammer.ReadAsync(profile, Pins, 126, 4, output, sim));
        await ExpectAsync<ArgumentException>(() => MicrowireProgrammer.ReadAsync(profile, new(0, 1, 2, 2), 0, 2, output, sim));
        Check(sim.Transactions == transactions, "invalid word alignment/capacity/pin collisions fail before GPIO access");
        var dummy = new MicrowireSimulation { BadDummy = true };
        await ExpectAsync<SerialEepromOperationException>(() => MicrowireProgrammer.ReadAsync(profile, Pins, 0, 2, output, dummy));
        Check(dummy.Direction == 0x80 && dummy.Data == 0x80, "dummy-zero rejection restores only declared pins");
        var dropped = new MicrowireSimulation { DropWrite = true };
        using var source = new MemoryStream([0x12, 0x34], writable: false);
        SerialEepromOperationException error = await ExpectAsync<SerialEepromOperationException>(() =>
            MicrowireProgrammer.ProgramAsync(profile, Pins, 0, source, 0, 2, dropped));
        Check(error.State.PossiblyChangedBytes == 2 && error.State.CompletedBytes == 0 && !dropped.WriteEnabled && dropped.WrittenWords.Count == 1,
            "Microwire verification failure reports the word and performs EWDS without a rewrite");
        var cancelled = new MicrowireSimulation();
        using var cts = new CancellationTokenSource();
        cancelled.AfterWrite = () => cts.Cancel();
        using var cancelSource = new MemoryStream([0x12, 0x34], writable: false);
        SerialEepromCanceledException cancel = await ExpectAsync<SerialEepromCanceledException>(() =>
            MicrowireProgrammer.ProgramAsync(profile, Pins, 0, cancelSource, 0, 2, cancelled, token: cts.Token));
        Check(cancel.State.PossiblyChangedBytes == 2 && !cancelled.WriteEnabled && cancelled.Direction == 0x80 && cancelled.Data == 0x80,
            "Microwire post-command cancellation cannot skip busy completion, EWDS or pin restoration");
    }

    private static async Task CheckSpiProtectionAsync(SpiEepromProfile profile)
    {
        var sim = new SpiSimulation { InitialStatus = 0xF0 };
        byte before = await SpiEepromProgrammer.ReadStatusAsync(profile, sim);
        byte all = await SpiEepromProgrammer.SetProtectionAsync(profile, SpiEepromProtectionMode.All, before, true, sim);
        Check(all == 0xFC && sim.StatusWrites.SequenceEqual(new byte[] { 0xFC }), "persistent BP All preserves WPEN and every reserved non-target bit");
        byte none = await SpiEepromProgrammer.SetProtectionAsync(profile, SpiEepromProtectionMode.None, all, true, sim);
        Check(none == 0xF0 && sim.StatusWrites.Last() == 0xF0, "persistent BP None preserves WPEN instead of writing all status bits zero");
        int calls = sim.Calls;
        await ExpectAsync<InvalidOperationException>(() => SpiEepromProgrammer.SetProtectionAsync(profile, SpiEepromProtectionMode.All, 0xF0, false, sim));
        Check(sim.Calls == calls, "unconfirmed persistent protection does not access hardware");
        await ExpectAsync<InvalidOperationException>(() => SpiEepromProgrammer.SetProtectionAsync(profile, SpiEepromProtectionMode.All, 0, true, sim));
        Check(sim.StatusWrites.Count == 2, "status changes after confirmation are rejected before WREN or WRSR");
        var protectedHardware = new SpiSimulation { InitialStatus = 0x8C, Fault = "status-wp" };
        SpiEepromStatusWriteException error = await ExpectAsync<SpiEepromStatusWriteException>(() =>
            SpiEepromProgrammer.SetProtectionAsync(profile, SpiEepromProtectionMode.None, 0x8C, true, protectedHardware));
        Check(error.StatusMayHaveChanged && error.Before == 0x8C && error.After == 0x8C && protectedHardware.StatusWrites.Single() == 0x80,
            "hardware WP rejection is reported by readback without clearing WPEN or retrying");
    }

    private static ChipCatalog Load(string path, Action<JsonObject>? mutate = null)
    {
        JsonObject root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "chips.json")))!.AsObject();
        mutate?.Invoke(root); File.WriteAllText(path, root.ToJsonString()); return ChipCatalog.Load(path);
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Serial EEPROM check failed: " + message);
    }
    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; } throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T error) { return error; } throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private sealed class SpiSimulation : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public byte[] Memory { get; } = new byte[32768];
        public string? Fault { get; init; }
        public int Calls { get; private set; }
        public int DisableCalls { get; private set; }
        public List<(int Address, int Length)> Writes { get; } = [];
        public List<(int Address, int Length)> Reads { get; } = [];
        public Action? AfterWrite { get; set; }
        public byte InitialStatus { init => status = value; }
        public List<byte> StatusWrites { get; } = [];
        private byte status;
        private int busy;
        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Calls++;
            Check(output.Length + inputLength <= 4096 && settings?.Clock == 6, "SPI EEPROM safe clock and one bounded CS transaction");
            byte[] data = [];
            switch (output[0])
            {
                case 5: data = [(byte)(status | (Fault == "protected" ? 12 : 0) | (busy-- > 0 || Fault == "busy" && Writes.Count > 0 ? 1 : 0))]; break;
                case 6: if (Fault != "wel") status |= 2; break;
                case 4: DisableCalls++; status &= 0xFD; break;
                case 1:
                    Check((status & 3) == 2 && output.Length == 2, "EEPROM persistent status write requires WEL and one byte");
                    StatusWrites.Add(output[1]);
                    if (Fault != "status-wp") status = output[1];
                    status &= 0xFD; busy = 1;
                    break;
                case 3:
                    int read = output[1] << 8 | output[2]; Reads.Add((read, inputLength));
                    data = Memory.AsSpan(read, inputLength).ToArray();
                    if (Fault == "readback" && Writes.Count > 0) data[0] ^= 1;
                    if (Fault == "short") data = data[..^1];
                    break;
                case 2:
                    int address = output[1] << 8 | output[2], count = output.Length - 3;
                    Check((status & 3) == 2 && address % 64 + count <= 64, "SPI EEPROM WEL and page boundary");
                    Writes.Add((address, count)); output.AsSpan(3).CopyTo(Memory.AsSpan(address));
                    status &= 0xFD; busy = 1; AfterWrite?.Invoke();
                    if (Fault == "transport") throw new IOException("write completion unknown");
                    break;
                default: throw new InvalidOperationException("Unexpected SPI EEPROM opcode");
            }
            return Task.FromResult(data);
        }
    }

    private sealed class MicrowireSimulation : IProgrammerGpioTransaction, IProgrammerGpioDebugger
    {
        public bool CanTransactGpio => true;
        public bool CanDebugGpio => true;
        public ushort[] Memory { get; } = Enumerable.Repeat((ushort)0xFFFF, 64).ToArray();
        public bool WriteEnabled { get; private set; }
        public bool BadDummy { get; init; }
        public bool DropWrite { get; init; }
        public byte Direction { get; private set; } = 0x80;
        public byte Data { get; private set; } = 0x80;
        public int Transactions { get; private set; }
        public List<(int Opcode, int Address)> Commands { get; } = [];
        public List<int> WrittenWords { get; } = [];
        public Action? AfterWrite { get; set; }
        private bool inside, cs, sk, output;
        private uint bits;
        private int bitCount, opcode, address, readBit, busyReads;
        private bool reading, writing, polling, cyclePending;
        public async Task<T> ExecuteGpioTransactionAsync<T>(Func<IProgrammerGpioDebugger, CancellationToken, Task<T>> operation, CancellationToken token = default)
        {
            Check(!inside, "Microwire transactions cannot nest"); inside = true; Transactions++;
            try { return await operation(this, token); }
            finally { inside = false; }
        }
        public Task<GpioState> ReadGpioAsync(CancellationToken token = default)
        {
            Check(inside, "all Microwire native accesses require the same exclusive callback"); token.ThrowIfCancellationRequested();
            bool signal = polling ? busyReads-- <= 0 : output;
            return Task.FromResult(new GpioState(Direction, (byte)((Data & ~8) | (signal ? 8 : 0))));
        }
        public Task SetGpioAsync(byte enableMask, byte outputMask, byte dataMask, CancellationToken token = default)
        {
            Check(inside && enableMask == 15, "Microwire uses exactly its four pins under the callback"); token.ThrowIfCancellationRequested();
            bool nextCs = (dataMask & 1) != 0, nextSk = (dataMask & 2) != 0, di = (dataMask & 4) != 0;
            Direction = (byte)((Direction & ~enableMask) | (outputMask & enableMask));
            Data = (byte)((Data & ~enableMask) | (dataMask & enableMask));
            if (!cs && nextCs)
            {
                bits = 0; bitCount = 0; reading = writing = false; readBit = 15; polling = cyclePending; output = false;
            }
            if (nextCs && !sk && nextSk)
            {
                if (polling) { }
                else if (reading) { output = (Memory[address] & 1 << readBit--) != 0; }
                else
                {
                    bits = bits << 1 | (di ? 1U : 0); bitCount++;
                    if (!writing && bitCount == 9)
                    {
                        Check((bits & 0x100) != 0, "Microwire start bit is one");
                        opcode = (int)(bits >> 6 & 3); address = (int)(bits & 63); Commands.Add((opcode, address));
                        if (opcode == 2) { reading = true; output = BadDummy; }
                        if (opcode == 1) { writing = true; bits = 0; bitCount = 0; }
                    }
                }
            }
            if (cs && !nextCs)
            {
                if (polling) { cyclePending = false; }
                else if (writing && bitCount == 16)
                {
                    Check(WriteEnabled, "Microwire write requires EWEN"); WrittenWords.Add(address);
                    if (!DropWrite) Memory[address] = (ushort)bits;
                    cyclePending = true; busyReads = 2; AfterWrite?.Invoke();
                }
                else if (!reading && !writing && bitCount == 9 && opcode == 0)
                    WriteEnabled = (address & 0x30) == 0x30;
                reading = writing = polling = false;
            }
            cs = nextCs; sk = nextSk;
            return Task.CompletedTask;
        }
    }
}
