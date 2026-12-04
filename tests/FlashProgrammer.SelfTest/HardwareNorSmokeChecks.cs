using System.Text.Json;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

/// <summary>Explicit, destructive W25Q32BV smoke test. Requires exact ID and an already-erased sector 0.</summary>
internal static class HardwareNorSmokeChecks
{
    private const string ChipKey = "w25q32bv-manual";
    private const long SectorBytes = 4096;
    private static readonly byte[] ExpectedId = [0xEF, 0x40, 0x16];
    private static readonly byte[] TestData = [0x53, 0x4E, 0x41, 0x4E, 0x44, 0x65, 0x72, 0x00,
        0x01, 0x7F, 0x80, 0xAA, 0x55, 0xFE, 0x0F, 0xF0];

    public static async Task<int> RunAsync(string resultDirectory)
    {
        resultDirectory = Path.GetFullPath(resultDirectory);
        Directory.CreateDirectory(resultDirectory);
        await using var file = new FileStream(Path.Combine(resultDirectory, "nor-smoke.jsonl"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await using var report = new StreamWriter(file);
        IProgrammerBackend[] backends = [new Ch347Backend()];
        var manager = new ProgrammerManager(backends);
        string stage = "starting";
        bool targetMayHaveChanged = false;
        int exitCode = 1;

        async Task RecordAsync(string result, string? detail = null)
        {
            await report.WriteLineAsync(JsonSerializer.Serialize(new
            {
                utc = DateTimeOffset.UtcNow,
                processId = Environment.ProcessId,
                stage,
                result,
                targetMayHaveChanged,
                session = manager.Current,
                detail
            }));
            await report.FlushAsync();
        }

        try
        {
            string catalogPath = Path.Combine(AppContext.BaseDirectory, "chips.json");
            ChipCatalog catalog = ChipCatalog.Load(catalogPath);
            ChipEntry chip = catalog.Chips.Single(entry => entry.Key == ChipKey);
            NorProgramProfile profile = NorProgramProfile.FromCatalog(catalog, chip);
            NorEraseOperation erase = profile.EraseOperations.Single(operation => operation.SizeBytes == SectorBytes);
            if (profile.CapacityBytes != 4 * 1024 * 1024 || profile.PageBytes != 256 || erase.Opcode != 0x20 ||
                profile.AddressStrategy != NorAddressStrategy.ThreeByte)
                throw new InvalidDataException("The reviewed W25Q32BV programming geometry does not match the smoke-test bounds.");
            await RecordAsync("passed", $"Catalog {catalog.Sha256}; chip {chip.Key}; capacity {profile.CapacityBytes}; page {profile.PageBytes}; sector {erase.SizeBytes}; erase opcode {erase.Opcode:X2}; SPI {profile.ActualClockHz} Hz.");

            stage = "scan-ch347";
            ProgrammerScanResult scan = await manager.ScanAsync();
            ProgrammerDevice[] devices = scan.Devices.Where(device => device.Functions.HasFlag(ProgrammerFunctions.Spi)).ToArray();
            if (devices.Length != 1 || devices[0].BackendId != "ch347")
                throw new IOException($"Expected exactly one SPI-capable CH347 device; found {devices.Length}. {string.Join(" | ", scan.Issues)}");
            ProgrammerConnection session = await manager.ConnectAsync(devices[0]);
            await RecordAsync("passed", $"Connected explicitly to CH347 {session.Device.Identity}; no target operation occurred during connection.");

            stage = "je-dec-id";
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                byte[] id = await manager.ReadNorJedecIdAsync(expectedSessionId: session.SessionId);
                await RecordAsync("passed", $"Read {attempt}/3: {Convert.ToHexString(id)}.");
                if (!id.SequenceEqual(ExpectedId))
                    throw new IOException($"JEDEC ID must be exactly {Convert.ToHexString(ExpectedId)}; received {Convert.ToHexString(id)}. No erase or program command has run.");
            }

            IProgrammerBackend backend = backends.Single(candidate => candidate.Id == session.Device.BackendId);
            if (backend is not IProgrammerNorMemoryReader { CanReadNorMemory: true } reader ||
                backend is not IProgrammerSpiDebugger { CanDebugSpi: true } spi ||
                !manager.CanReadNorMemory || !manager.CanReadNorJedecId)
                throw new NotSupportedException("The connected CH347 does not expose the required bounded NOR read and SPI operations.");

            var plan = new NorReadPlan(chip.Key, catalog.Sha256, profile.CapacityBytes, 0, SectorBytes, profile.ReadCommand, profile.ClockHz);
            stage = "preflight-sector-0-erased";
            NorRangeCheckResult initial = await manager.CheckNorErasedAsync(session.SessionId, plan);
            if (!initial.IsComplete || initial.DifferenceCount != 0)
                throw new IOException($"Sector 0 is not fully erased: checked {initial.BytesChecked}/{initial.RequestedBytes}, differences {initial.DifferenceCount}, first {initial.FirstDifferenceAddress:X8}={initial.Actual:X2}. No erase or program command has run.");
            await RecordAsync("passed", $"Verified all {initial.BytesChecked} bytes at 0x00000000 are FF before any destructive operation.");

            stage = "erase-sector-0-initial";
            targetMayHaveChanged = true;
            await RecordAsync("started", "Erasing exactly sector 0 (4096 bytes).");
            long erased = await NorProgrammer.EraseAsync(profile, 0, SectorBytes, erase, spi, reader);
            await RecordAsync("passed", $"Erase completed and verified {erased} bytes.");

            stage = "program-test-data";
            await RecordAsync("started", $"Programming {TestData.Length} bytes at address 0; payload {Convert.ToHexString(TestData)}.");
            using (var image = new MemoryStream(TestData, writable: false))
            {
                long programmed = await NorProgrammer.ProgramAsync(profile, 0, image, 0, TestData.Length, spi, reader);
                await RecordAsync("passed", $"Program completed and verified {programmed} bytes.");
            }

            stage = "readback-test-data";
            var payloadPlan = new NorReadPlan(chip.Key, catalog.Sha256, profile.CapacityBytes, 0,
                TestData.Length, profile.ReadCommand, profile.ClockHz);
            using (var expected = new MemoryStream(TestData, writable: false))
            {
                NorRangeCheckResult readback = await manager.VerifyNorAsync(session.SessionId, payloadPlan, expected);
                if (!readback.IsComplete || readback.DifferenceCount != 0)
                    throw new IOException($"Read-back mismatch: checked {readback.BytesChecked}/{readback.RequestedBytes}, differences {readback.DifferenceCount}, first {readback.FirstDifferenceAddress:X8} expected {readback.Expected:X2} actual {readback.Actual:X2}.");
            }
            await RecordAsync("passed", $"Exact {TestData.Length}-byte read-back: {Convert.ToHexString(TestData)}.");

            stage = "erase-sector-0-final";
            await RecordAsync("started", "Erasing exactly sector 0 (4096 bytes) after the read-back check.");
            erased = await NorProgrammer.EraseAsync(profile, 0, SectorBytes, erase, spi, reader);
            NorRangeCheckResult final = await manager.CheckNorErasedAsync(session.SessionId, plan);
            if (erased != SectorBytes || !final.IsComplete || final.DifferenceCount != 0)
                throw new IOException($"Final erase verification failed: erase reported {erased}, checked {final.BytesChecked}/{final.RequestedBytes}, differences {final.DifferenceCount}.");
            targetMayHaveChanged = false;
            stage = "complete";
            await RecordAsync("passed", $"Final sector-0 erase verified: all {final.BytesChecked} bytes are FF.");
            exitCode = 0;
        }
        catch (Exception error)
        {
            await RecordAsync("failed", error.ToString());
            Console.Error.WriteLine($"NOR smoke test stopped at {stage}; targetMayHaveChanged={targetMayHaveChanged}. {error.Message}");
        }
        finally
        {
            try
            {
                await manager.DisconnectAsync();
                await RecordAsync("passed", "CH347 disconnected.");
            }
            catch (Exception error)
            {
                exitCode = 1;
                await RecordAsync("failed", "Disconnect failed: " + error);
            }
            try
            {
                await manager.DisposeAsync();
                await RecordAsync("passed", "Programmer manager disposed.");
            }
            catch (Exception error)
            {
                exitCode = 1;
                await RecordAsync("failed", "Dispose failed: " + error);
            }
        }

        Console.WriteLine($"W25Q32BV NOR smoke test {(exitCode == 0 ? "passed" : "failed")}; report: {Path.Combine(resultDirectory, "nor-smoke.jsonl")}; targetMayHaveChanged={targetMayHaveChanged}.");
        return exitCode;
    }
}
