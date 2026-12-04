using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;
using FlashProgrammer.Devices;

namespace FlashProgrammer.SelfTest;

/// <summary>Explicit W25Q32BV qualification. It first saves and validates a complete read-only image.</summary>
internal static class HardwareNorQualificationChecks
{
    private const string ChipKey = "w25q32bv-manual";
    private const int ChipBytes = 4 * 1024 * 1024;
    private const long SectorBytes = 4096;
    private static readonly byte[] ExpectedId = [0xEF, 0x40, 0x16];
    private static readonly byte[] TestData = [0x53, 0x4E, 0x41, 0x4E, 0x44, 0x65, 0x72, 0x00,
        0x01, 0x7F, 0x80, 0xAA, 0x55, 0xFE, 0x0F, 0xF0];

    public static async Task<int> RunAsync(string resultDirectory, bool extended = false)
    {
        resultDirectory = Path.GetFullPath(resultDirectory);
        Directory.CreateDirectory(resultDirectory);
        string reportPath = Path.Combine(resultDirectory, "nor-qualification.jsonl");
        await using var file = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await using var report = new StreamWriter(file);
        using var traceFile = new FileStream(Path.Combine(resultDirectory, "nor-frames.log"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var trace = new TextWriterTraceListener(traceFile);
        Trace.Listeners.Add(trace);
        Trace.AutoFlush = true;
        IProgrammerBackend[] backends = [new Ch347Backend()];
        var manager = new ProgrammerManager(backends);
        string stage = "starting";
        bool targetMayHaveChanged = false;
        int exitCode = 1;
        HardwareNorFullQualificationChecks.RecordedSpi? recordedSpi = null;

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
            ChipCatalog catalog = ChipCatalog.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
            ChipEntry chip = catalog.Chips.Single(entry => entry.Key == ChipKey);
            NorProgramProfile profile = NorProgramProfile.FromCatalog(catalog, chip);
            NorEraseOperation erase = profile.EraseOperations.Single(operation => operation.SizeBytes == SectorBytes);
            if (profile.CapacityBytes != ChipBytes || profile.PageBytes != 256 || erase.Opcode != 0x20 ||
                profile.AddressStrategy != NorAddressStrategy.ThreeByte)
                throw new InvalidDataException("The reviewed W25Q32BV geometry does not match this qualification.");
            await RecordAsync("passed", $"Catalog {catalog.Sha256}; chip {chip.Key}; capacity {profile.CapacityBytes}; page {profile.PageBytes}; sector {erase.SizeBytes}; erase opcode {erase.Opcode:X2}.");
            await RecordAsync("passed", "Target is the previously user-selected manual model; EF4016 is shared by variants and does not establish its suffix. " +
                (extended ? "Extended qualification changes BP/CMP only and exercises the complete 4MiB array." : "No status-register writes are part of this qualification."));

            stage = "scan-ch347";
            ProgrammerScanResult scan = await manager.ScanAsync();
            ProgrammerDevice[] devices = scan.Devices.Where(device => device.Functions.HasFlag(ProgrammerFunctions.Spi)).ToArray();
            if (devices.Length != 1 || devices[0].BackendId != "ch347")
                throw new IOException($"Expected exactly one SPI-capable CH347 device; found {devices.Length}. {string.Join(" | ", scan.Issues)}");
            ProgrammerConnection session = await manager.ConnectAsync(devices[0]);
            await RecordAsync("passed", $"Connected explicitly to CH347 {session.Device.Identity}; no target operation occurred during connection.");

            IProgrammerBackend backend = backends.Single(candidate => candidate.Id == session.Device.BackendId);
            if (backend is not IProgrammerNorMemoryReader { CanReadNorMemory: true } reader ||
                backend is not IProgrammerSpiDebugger { CanDebugSpi: true } spi ||
                !manager.CanReadNorMemory || !manager.CanReadNorJedecId)
                throw new NotSupportedException("The connected CH347 does not expose the required bounded NOR and SPI operations.");
            if (extended) spi = recordedSpi = new(spi, Path.Combine(resultDirectory, "spi-transactions.jsonl"));

            stage = "je-dec-id";
            byte[] id = await manager.ReadNorJedecIdAsync(expectedSessionId: session.SessionId);
            await RecordAsync("passed", $"JEDEC ID: {Convert.ToHexString(id)}.");
            if (!id.SequenceEqual(ExpectedId))
                throw new IOException($"JEDEC ID must be exactly {Convert.ToHexString(ExpectedId)}; received {Convert.ToHexString(id)}. No destructive operation has run.");

            stage = "status-register";
            SpiDebugSettings statusSettings = new(Mode: 0, Clock: profile.ClockIndex, LsbFirst: false,
                ChipSelect: 0, ReadOutputDefault: 0xFF);
            byte[] statusFrame = await spi.ExecuteSpiTransferAsync(SpiTransferKind.FullDuplex, [0x05, 0xFF], 2,
                statusSettings);
            if (statusFrame.Length != 2)
                throw new IOException($"Status frame returned {statusFrame.Length} bytes; expected 2.");
            byte status = statusFrame[1];
            await RecordAsync("passed", $"RDSR 05 FF: {Convert.ToHexString(statusFrame)}; status={status:X2}.");
            if (status == 0xFF || (status & profile.BusyMask) != 0)
                throw new IOException($"Initial status is not a valid ready W25Q32BV status: {status:X2}. No destructive operation has run.");

            NorStatusProfile? statusProfile = null;
            NorStatusSnapshot? originalStatus = null;
            if (extended)
            {
                stage = "original-status-registers";
                statusProfile = NorStatusProfile.FromCatalog(catalog, chip);
                originalStatus = await NorStatusRegisters.ReadAsync(statusProfile, spi, manualTargetConfirmed: true);
                await File.WriteAllBytesAsync(Path.Combine(resultDirectory, "sreg-original.bin"), [originalStatus.Sr1, originalStatus.Sr2]);
                await RecordAsync("passed", $"Original SR1={originalStatus.Sr1:X2}; SR2={originalStatus.Sr2:X2}. Saved before any write.");
                HardwareNorFullQualificationChecks.ValidateOriginalStatus(statusProfile, originalStatus);
            }

            stage = "full-chip-backup";
            string backupPath = Path.Combine(resultDirectory, "w25q32bv-full-4MiB.bin");
            var plan = new NorReadPlan(chip.Key, catalog.Sha256, profile.CapacityBytes, 0,
                profile.CapacityBytes, profile.ReadCommand, profile.ClockHz);
            NorReadResult backup = await manager.ReadNorToFileAsync(session.SessionId, plan, backupPath);
            byte[] backupImage = await File.ReadAllBytesAsync(backup.OutputPath);
            string hash = Convert.ToHexString(SHA256.HashData(backupImage));
            long nonFf = backupImage.LongCount(value => value != 0xFF);
            await RecordAsync("passed", $"Complete image saved to {backup.OutputPath}; metadata {backup.MetadataPath}; bytes={backup.ValidLength}; SHA256={hash}; nonFF={nonFf}.");
            if (backup.ValidLength != profile.CapacityBytes || backupImage.Length != ChipBytes || !extended && !IsAcceptedPreflightImage(backupImage))
                throw new IOException($"Full-chip preflight matches neither all-FF nor the exact prior test payload with all other bytes FF (bytes={backup.ValidLength}, nonFF={nonFf}). No destructive operation has run.");
            if (extended)
            {
                targetMayHaveChanged = true;
                await HardwareNorFullQualificationChecks.RunAsync(resultDirectory, manager, session, profile,
                    statusProfile!, originalStatus!, recordedSpi!, reader, async (nextStage, result, detail) =>
                    {
                        stage = nextStage;
                        await RecordAsync(result, detail);
                    });
                targetMayHaveChanged = false;
                stage = "complete";
                await RecordAsync("passed", "Extended Q32 qualification complete: full array FF and original SREG restored; testing did change the array and BP/CMP during the run.");
                exitCode = 0;
            }
            else
            {
            await RecordAsync("passed", nonFf == 0 ? "Preflight image is entirely FF." :
                $"Preflight image contains exactly {Convert.ToHexString(TestData)} at address 0, and all remaining bytes are FF.");

            stage = "erase-sector-0-initial";
            targetMayHaveChanged = true;
            await RecordAsync("started", "Erasing exactly sector 0 (4096 bytes) after the complete image preflight.");
            long erased = await NorProgrammer.EraseAsync(profile, 0, SectorBytes, erase, spi, reader);
            await RecordAsync("passed", $"Initial erase completed and verified {erased} bytes.");

            stage = "program-test-data";
            await RecordAsync("started", $"Programming {TestData.Length} bytes at address 0; payload {Convert.ToHexString(TestData)}.");
            using (var image = new MemoryStream(TestData, writable: false))
                await NorProgrammer.ProgramAsync(profile, 0, image, 0, TestData.Length, spi, reader);
            await RecordAsync("passed", "Program operation completed and its immediate readback matched.");

            stage = "readback-test-data";
            var payloadPlan = new NorReadPlan(chip.Key, catalog.Sha256, profile.CapacityBytes, 0,
                TestData.Length, profile.ReadCommand, profile.ClockHz);
            using (var expected = new MemoryStream(TestData, writable: false))
            {
                NorRangeCheckResult readback = await manager.VerifyNorAsync(session.SessionId, payloadPlan, expected);
                if (!readback.IsComplete || readback.DifferenceCount != 0)
                    throw new IOException($"Read-back mismatch: checked {readback.BytesChecked}/{readback.RequestedBytes}, differences {readback.DifferenceCount}.");
            }
            await RecordAsync("passed", $"Exact {TestData.Length}-byte read-back: {Convert.ToHexString(TestData)}.");

            stage = "erase-sector-0-final";
            await RecordAsync("started", "Erasing exactly sector 0 (4096 bytes) after the read-back check.");
            erased = await NorProgrammer.EraseAsync(profile, 0, SectorBytes, erase, spi, reader);
            NorRangeCheckResult final = await manager.CheckNorErasedAsync(session.SessionId,
                new NorReadPlan(chip.Key, catalog.Sha256, profile.CapacityBytes, 0, SectorBytes, profile.ReadCommand, profile.ClockHz));
            if (erased != SectorBytes || !final.IsComplete || final.DifferenceCount != 0)
                throw new IOException($"Final erase verification failed: erase reported {erased}, differences {final.DifferenceCount}.");
            targetMayHaveChanged = false;
            stage = "complete";
            await RecordAsync("passed", $"Final sector-0 erase verified: all {final.BytesChecked} bytes are FF.");
            exitCode = 0;
            }
        }
        catch (Exception error)
        {
            await RecordAsync("failed", error.ToString());
            Console.Error.WriteLine($"NOR qualification stopped at {stage}; targetMayHaveChanged={targetMayHaveChanged}. {error.Message}");
        }
        finally
        {
            try { await manager.DisconnectAsync(); await RecordAsync("passed", "CH347 disconnected."); }
            catch (Exception error) { exitCode = 1; await RecordAsync("failed", "Disconnect failed: " + error); }
            try { await manager.DisposeAsync(); await RecordAsync("passed", "Programmer manager disposed."); }
            catch (Exception error) { exitCode = 1; await RecordAsync("failed", "Dispose failed: " + error); }
            Trace.Listeners.Remove(trace);
            recordedSpi?.Dispose();
        }

        Console.WriteLine($"W25Q32BV NOR qualification {(exitCode == 0 ? "passed" : "failed")}; report: {reportPath}; targetMayHaveChanged={targetMayHaveChanged}.");
        return exitCode;
    }

    private static bool IsAcceptedPreflightImage(ReadOnlySpan<byte> image)
    {
        return image.Length == ChipBytes && (image.IndexOfAnyExcept((byte)0xFF) < 0 ||
            image.StartsWith(TestData) && image[TestData.Length..].IndexOfAnyExcept((byte)0xFF) < 0);
    }

    internal static void CheckPreflightImages()
    {
        byte[] image = new byte[ChipBytes];
        Array.Fill(image, (byte)0xFF);
        Check(IsAcceptedPreflightImage(image), "accepts a complete all-FF image");
        TestData.CopyTo(image, 0);
        Check(IsAcceptedPreflightImage(image), "accepts only the exact prior payload and FF remainder");
        foreach (int offset in new[] { TestData.Length, 4096, ChipBytes - 1 })
        {
            image[offset] = 0;
            Check(!IsAcceptedPreflightImage(image), "rejects non-FF bytes outside the test payload");
            image[offset] = 0xFF;
        }
        for (int offset = 0; offset < TestData.Length; offset++)
        {
            image[offset] ^= 1;
            Check(!IsAcceptedPreflightImage(image), "rejects every one-byte payload difference");
            image[offset] ^= 1;
        }
        Check(!IsAcceptedPreflightImage(image.AsSpan(0, image.Length - 1)), "rejects an incomplete image");
        Console.WriteLine("PASS: hardware qualification image gate accepts only complete all-FF or exact prior payload with FF remainder (offline only)");

        static void Check(bool accepted, string detail)
        {
            if (!accepted) throw new InvalidDataException("Qualification preflight " + detail);
        }
    }
}
