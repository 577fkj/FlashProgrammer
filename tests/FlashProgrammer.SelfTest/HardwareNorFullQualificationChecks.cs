using System.Security.Cryptography;
using System.Text.Json;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

/// <summary>Explicit extended test of the previously selected 4MiB Q32, never called by offline checks.</summary>
internal static class HardwareNorFullQualificationChecks
{
    private const int ChipBytes = 4 * 1024 * 1024;
    private const byte BpMask = 0x1C, CmpMask = 0x40;
    private static readonly byte[] Probe = [0x53, 0x4E, 0x41, 0x4E, 0x44, 0x65, 0x72, 0x00,
        0x01, 0x7F, 0x80, 0xAA, 0x55, 0xFE, 0x0F, 0xF0];

    public static void ValidateOriginalStatus(NorStatusProfile profile, NorStatusSnapshot original)
    {
        if (profile.EditorProtocol.Strategy != "w25q32bv-status-v1" || profile.Registers.Count != 2 ||
            (original.Sr1 & 0x83) != 0 || (original.Sr2 & 0x81) != 0 || original.Sr3 != 0)
            throw new InvalidOperationException("Extended qualification requires the reviewed Q32 layout, idle/WEL=0/SUS=0, SRP0=SRP1=0. No status write occurred.");
    }

    private static NorStatusSnapshot Protection(NorStatusSnapshot before, bool protect)
        => before with { Sr1 = (byte)((before.Sr1 & ~BpMask) | (protect ? BpMask : 0)), Sr2 = (byte)(before.Sr2 & ~CmpMask) };

    private static void ValidateChange(NorStatusSnapshot original, NorStatusSnapshot desired)
    {
        if (((original.Sr1 ^ desired.Sr1) & ~BpMask) != 0 || ((original.Sr2 ^ desired.Sr2) & ~CmpMask) != 0 || original.Sr3 != desired.Sr3)
            throw new InvalidOperationException("Qualification may change BP/CMP only; SRP, QE, OTP/LB and every unrelated bit must remain exact.");
    }

    public static async Task RunAsync(string directory, ProgrammerManager manager, ProgrammerConnection session,
        NorProgramProfile profile, NorStatusProfile statusProfile, NorStatusSnapshot original, RecordedSpi spi,
        IProgrammerNorMemoryReader reader, Func<string, string, string, Task> log)
    {
        NorEraseOperation sector = profile.EraseOperations.Single(item => item.SizeBytes == 4096);
        NorEraseOperation block32 = profile.EraseOperations.Single(item => item.SizeBytes == 32768);
        NorEraseOperation block64 = profile.EraseOperations.Single(item => item.SizeBytes == 65536);

        async Task<NorStatusSnapshot> ReadStatusAsync(string name)
        {
            NorStatusSnapshot value = await NorStatusRegisters.ReadAsync(statusProfile, spi, manualTargetConfirmed: true);
            await File.WriteAllBytesAsync(Path.Combine(directory, name + ".bin"), [value.Sr1, value.Sr2]);
            await log(name, "passed", $"SR1={value.Sr1:X2}; SR2={value.Sr2:X2}. Complete two-register readback saved.");
            ValidateChange(original, value);
            return value;
        }

        async Task<NorStatusSnapshot> WriteStatusAsync(string name, NorStatusSnapshot before, NorStatusSnapshot desired)
        {
            ValidateChange(original, desired);
            await log(name, "started", $"SR1 {before.Sr1:X2}->{desired.Sr1:X2}; SR2 {before.Sr2:X2}->{desired.Sr2:X2}; only BP/CMP may change. Production NorStatusRegisters.WriteAsync uses 06 + combined 01 SR1 SR2 only if changed.");
            NorStatusSnapshot written = await NorStatusRegisters.WriteAsync(statusProfile, before, desired, true, spi, manualTargetConfirmed: true);
            NorStatusSnapshot read = await ReadStatusAsync(name + "-readback");
            if (written != desired || read != desired) throw new IOException("Independent full SREG readback mismatch.");
            await log(name, "passed", $"Exact SR1={read.Sr1:X2}; SR2={read.Sr2:X2}; unchanged bits and OTP/QE/SRP preserved.");
            return read;
        }

        async Task<byte[]> ReadImageAsync(string name, long address, int length)
        {
            var readPlan = new NorReadPlan(profile.ChipKey, profile.CatalogSha256, profile.CapacityBytes, address, length, profile.ReadCommand, profile.ClockHz);
            string path = Path.Combine(directory, name + ".bin");
            NorReadResult read = await manager.ReadNorToFileAsync(session.SessionId, readPlan, path);
            byte[] data = await File.ReadAllBytesAsync(path);
            if (read.ValidLength != length || data.Length != length) throw new IOException("Incomplete qualification readback.");
            await log(name, "passed", $"Read [{address:X6},{address + length - 1:X6}]; bytes={length}; SHA256={Convert.ToHexString(SHA256.HashData(data))}; file={path}.");
            return data;
        }

        async Task EraseAsync(string name, long address, long length, NorEraseOperation operation)
        {
            await log(name, "started", $"May change array [{address:X6},{address + length - 1:X6}]; opcode {operation.Opcode:X2}; exact unit {operation.SizeBytes}.");
            long done = await NorProgrammer.EraseAsync(profile, address, length, operation, spi, reader);
            if (done != length) throw new IOException("Incomplete erase.");
            await log(name, "passed", $"Erased and blank-verified {done} bytes.");
        }

        // Rev H §7.1.11: CMP=0/BP=111 protects all addresses, regardless of SEC/TB.
        NorStatusSnapshot unprotected = Protection(original, false);
        NorStatusSnapshot current = await WriteStatusAsync("initial-unlock", original, unprotected);
        await EraseAsync("prepare-protection-sector", 0, 4096, sector);
        NorStatusSnapshot protectedStatus = Protection(current, true);
        current = await WriteStatusAsync("set-bp-all", current, protectedStatus);
        await log("protected-write-negative", "started", "BP=111/CMP=0 protects 000000-3FFFFF (Q32 Rev H §7.1.11). Attempt exactly 16 bytes at 000000; expected ignored Page Program and unchanged sector.");
        int pageCommands = spi.PageProgramAttempts;
        try
        {
            using var probe = new MemoryStream(Probe, writable: false);
            await NorProgrammer.ProgramAsync(profile, 0, probe, 0, Probe.Length, spi, reader);
            throw new IOException("Protected write unexpectedly succeeded.");
        }
        catch (NorProgrammingException error) when (IsExpectedProtectedWrite(error) && spi.PageProgramAttempts == pageCommands + 1)
        {
            await log("protected-write-negative", "expected-rejection", error.ToString());
        }
        byte[] unchanged = await ReadImageAsync("protected-write-sector-readback", 0, 4096);
        if (unchanged.AsSpan().IndexOfAnyExcept((byte)0xFF) >= 0) throw new IOException("Protected Page Program changed the target sector.");
        // An ignored protected Page Program can leave WEL set; WRDI only clears that volatile latch.
        await spi.ExecuteSpiTransferAsync(SpiTransferKind.Write, [0x04], 0, new SpiDebugSettings(Clock: profile.ClockIndex));
        current = await ReadStatusAsync("protected-after-wrdi");
        if (current != protectedStatus) throw new IOException("Protection or unrelated SREG bits changed after the negative write test.");
        await log("protected-write-negative", "passed", "One actual 02 Page Program was attempted; all 4096 sector bytes stayed FF and both SREG bytes still match BP=111/CMP=0.");

        // Same profile-defined BP/CMP clear and production write call as the application's unlock button.
        current = await WriteStatusAsync("production-unlock", current, Protection(current, false));
        using (var probe = new MemoryStream(Probe, writable: false))
        {
            await log("unprotected-write-positive", "started", "May change array 000000-00000F; same 16-byte probe as the protected negative test.");
            if (await NorProgrammer.ProgramAsync(profile, 0, probe, 0, Probe.Length, spi, reader) != Probe.Length)
                throw new IOException("Incomplete unprotected probe write.");
        }
        if (!(await ReadImageAsync("unprotected-probe-readback", 0, Probe.Length)).SequenceEqual(Probe))
            throw new IOException("Unprotected probe readback mismatch.");
        await log("unprotected-write-positive", "passed", "The same 16 bytes now program and independently read back exactly, demonstrating effective BP/CMP unlock.");

        await EraseAsync("prepare-cross-boundary", 0, 8192, sector);
        const int boundaryAddress = 4096 - 8, boundaryLength = 544;
        byte[] boundaryData = Pattern(boundaryLength);
        await File.WriteAllBytesAsync(Path.Combine(directory, "cross-boundary-input.bin"), boundaryData);
        await log("cross-page-sector-program", "started", "May change array 000FF8-001217; 544 bytes across the 001000 sector boundary and four 256-byte pages.");
        using (var input = new MemoryStream(boundaryData, writable: false))
            if (await NorProgrammer.ProgramAsync(profile, boundaryAddress, input, 0, boundaryData.Length, spi, reader) != boundaryData.Length)
                throw new IOException("Incomplete cross-boundary write.");
        byte[] boundaryReadback = await ReadImageAsync("cross-boundary-two-sectors", 0, 8192);
        byte[] boundaryExpected = Enumerable.Repeat((byte)0xFF, 8192).ToArray();
        boundaryData.CopyTo(boundaryExpected, boundaryAddress);
        if (!boundaryReadback.SequenceEqual(boundaryExpected)) throw new IOException("Cross-boundary payload or surrounding erased bytes differ.");
        await log("cross-page-sector-program", "passed", "All 8192 bytes match: 544-byte payload exact, surrounding bytes FF.");
        await EraseAsync("erase32-boundary-cleanup", 0, 32768, block32);

        byte[] fullImage = Pattern(ChipBytes);
        string inputPath = Path.Combine(directory, "full-chip-pattern.bin");
        await File.WriteAllBytesAsync(inputPath, fullImage);
        string inputHash = Convert.ToHexString(SHA256.HashData(fullImage));
        NorAutoProgramPlan automatic = NorAutoProgramPlan.Create(profile, 0, ChipBytes, block64, inputHash, true);
        await log("full-chip-auto-program", "started", $"May change entire array 000000-3FFFFF. Production NorAutoProgrammer: 64 exact D8 erase units, 16384 page programs, final verification per block; input {inputPath}; SHA256={inputHash}.");
        using (var input = File.OpenRead(inputPath))
        {
            var progress = new RecordedProgress(directory, "full-chip-auto-program");
            if (await NorAutoProgrammer.ExecuteAsync(automatic, input, 0, spi, reader, progress) != ChipBytes)
                throw new IOException("Incomplete full-chip automatic programming.");
        }
        await log("full-chip-auto-program", "passed", "Production automatic erase/program/verify completed all 4194304 bytes.");
        byte[] fullReadback = await ReadImageAsync("full-chip-pattern-readback", 0, ChipBytes);
        if (!fullReadback.SequenceEqual(fullImage)) throw new IOException("Independent full-chip image comparison failed.");
        await log("full-chip-independent-verify", "passed", $"4194304 bytes exactly match; SHA256={inputHash}.");

        await EraseAsync("full-chip-final-erase", 0, ChipBytes, block64);
        byte[] erased = await ReadImageAsync("full-chip-final-ff", 0, ChipBytes);
        if (erased.AsSpan().IndexOfAnyExcept((byte)0xFF) >= 0) throw new IOException("Final full-chip readback is not entirely FF.");
        current = await ReadStatusAsync("before-original-status-restore");
        _ = await WriteStatusAsync("restore-original-status", current, original);
        await log("full-chip-final-state", "passed", $"Entire array 000000-3FFFFF read back FF; original SR1={original.Sr1:X2}, SR2={original.Sr2:X2} restored exactly. No OTP, SRP, QE or unrelated bit changed.");
    }

    private static bool IsExpectedProtectedWrite(NorProgrammingException error)
        => error.OperationAddress == 0 && error.VerifiedBytes == 0 && error.InnerException is IOException inner &&
           inner.Message.StartsWith("NOR verification failed at 0x00000000: expected 0x53, actual 0xFF.", StringComparison.Ordinal);

    private static byte[] Pattern(int length)
        => Enumerable.Range(0, length).Select(i => (byte)((i * 73) ^ (i >> 8) ^ (i >> 16) ^ 0xA5)).ToArray();

    internal static void CheckOffline()
    {
        for (int sr1 = 0; sr1 < 256; sr1++)
        for (int sr2 = 0; sr2 < 256; sr2++)
        {
            var before = new NorStatusSnapshot((byte)sr1, (byte)sr2, 0);
            NorStatusSnapshot all = Protection(before, true), none = Protection(all, false);
            ValidateChange(before, all); ValidateChange(before, none);
            if ((all.Sr1 & BpMask) != BpMask || (all.Sr2 & CmpMask) != 0 || (none.Sr1 & BpMask) != 0 || (none.Sr2 & CmpMask) != 0)
                throw new InvalidOperationException("Incorrect protection masks.");
        }
        var original = new NorStatusSnapshot(0x60, 0x3A, 0);
        foreach (NorStatusSnapshot forbidden in new[] { original with { Sr1 = 0xE0 }, original with { Sr2 = 0x38 }, original with { Sr2 = 0x3B }, original with { Sr2 = 0x32 } })
        {
            bool rejected = false;
            try { ValidateChange(original, forbidden); }
            catch (InvalidOperationException) { rejected = true; }
            if (!rejected) throw new InvalidOperationException("Qualification accepted SRP/QE/OTP changes.");
        }
        var expected = new NorProgrammingException("expected", 0, 0, true,
            new IOException("NOR verification failed at 0x00000000: expected 0x53, actual 0xFF."));
        if (!IsExpectedProtectedWrite(expected) || IsExpectedProtectedWrite(new NorProgrammingException("transport", 0, 0, true, new IOException("transfer failed"))))
            throw new InvalidOperationException("Protected negative-test classification is incorrect.");
        byte[] pattern = Pattern(ChipBytes);
        if (pattern.Length != ChipBytes || pattern[0] == pattern[256] || pattern[0] == pattern[65536] || pattern[^1] != Pattern(ChipBytes)[^1])
            throw new InvalidOperationException("Full-chip address pattern is not deterministic/address-sensitive.");
        Console.WriteLine("PASS: extended qualification BP/CMP-only masks, immutable-bit rejection, expected negative classification and full-chip pattern (offline only)");
    }

    private sealed class RecordedProgress(string directory, string stage) : IProgress<long>
    {
        public void Report(long value) => File.AppendAllText(Path.Combine(directory, "progress.jsonl"),
            JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, stage, verifiedBytes = value }) + Environment.NewLine);
    }

    internal sealed class RecordedSpi(IProgrammerSpiDebugger inner, string path) : IProgrammerSpiDebugger, IDisposable
    {
        private readonly StreamWriter writer = new(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        public bool CanDebugSpi => inner.CanDebugSpi;
        public int PageProgramAttempts { get; private set; }
        public async Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            if (kind == SpiTransferKind.Write && output[0] == 0x02) PageProgramAttempts++;
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, phase = "request", kind, tx = Convert.ToHexString(output), inputLength, settings }));
            await writer.FlushAsync();
            try
            {
                byte[] response = await inner.ExecuteSpiTransferAsync(kind, output, inputLength, settings, token);
                await writer.WriteLineAsync(JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, phase = "response", rx = Convert.ToHexString(response), success = true }));
                await writer.FlushAsync();
                return response;
            }
            catch (Exception error)
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, phase = "response", success = false, error = error.ToString() }));
                await writer.FlushAsync();
                throw;
            }
        }
        public void Dispose() => writer.Dispose();
    }
}
