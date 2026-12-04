using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class NorAdvancedChecks
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "nor-advanced-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "chips.json");
            ChipCatalog reference = Load(path);
            NorStatusProfile readProfile = Status(reference);
            Check(readProfile.Registers.Count == 3 && readProfile.Registers[0].EditableMask == 0x1C &&
                readProfile.Registers[1].EditableMask == 0x40 && readProfile.Registers[2].EditableMask == 0,
                "W25 status editor exposes only catalog-reviewed BP/CMP fields");
            Check(readProfile.Registers[0].Fields.Select(field => field.Key).SequenceEqual(["SRP", "SEC", "TB", "BP", "WEL", "BUSY"]) &&
                readProfile.Registers[1].Fields.Select(field => field.Key).SequenceEqual(["SUS", "CMP", "LB", "QE", "SRL"]),
                "W25Q64 status editor uses exact-model register fields");
            var sim = new Simulation();
            Check(await NorStatusRegisters.ReadAsync(readProfile, sim) == new NorStatusSnapshot(0, 2, 0x60),
                "status reads remain available and use exact ID plus all three register reads");
        Check(sim.Commands.Where(call => call.Output[0] == 0x9F).All(call =>
                call.Output.SequenceEqual(new byte[] { 0x9F, 0xFF, 0xFF, 0xFF }) && call.InputLength == 4) &&
              sim.Commands.Where(call => call.Output[0] is 0x05 or 0x35 or 0x15).All(call =>
                call.Output.Length == 2 && call.Output[1] == 0xFF && call.InputLength == 2) &&
              sim.Commands.Where(call => call.Output[0] is 0x06 or 0x50 or 0x01).All(call => call.InputLength == 0),
            "NOR status ID and register reads clock with FF in one full-duplex frame, while write commands remain write-only");
            CheckGdCatalogSurface(reference);
            Expect<ArgumentException>(() => NorStatusProfile.FromCatalog(Load(path), W25(reference)));
            Expect<InvalidDataException>(() => Load(path, root => Nor(root).AsObject().Remove("norStatus")));
            Expect<InvalidDataException>(() => Load(path, root => Nor(root)["idMatch"]![0]!["value"] = "EF4018"));
            Check(Status(Load(path, root => Nor(root)["model"] = "Protocol display name")).Registers.Count == 3,
                "status support follows its protocol independently of the displayed model");
            Expect<InvalidDataException>(() => Load(path, root => Nor(root)["norStatus"]!["bpMask"] = "3C"));
            Expect<InvalidDataException>(() => Load(path, root => Nor(root)["norStatus"]!["refreshWaitMs"] = "1"));

            ChipCatalog catalog = Load(path);
            NorProgramProfile profile = NorProgramProfile.FromCatalog(catalog, W25(catalog));
            await CheckTypedStatusWriteAsync(Status(catalog));
            await CheckGdStatusWriteAsync(catalog);
            await CheckStatusWritesAsync(Status(catalog));
            await CheckAutomaticAsync(profile);
            await CheckAutomaticFailuresAsync(profile);
            Console.WriteLine("PASS: NOR exact auto erase/program/verify plans, frozen digest, precise modification evidence, volatile protection RMW and status/profile/lock/readback gates");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task CheckTypedStatusWriteAsync(NorStatusProfile profile)
    {
        var sim = new Simulation { Sr1 = 0x60, Sr2 = 0x3A, Sr3 = 0x60 };
        NorStatusSnapshot expected = await NorStatusRegisters.ReadAsync(profile, sim);
        NorStatusSnapshot desired = expected with { Sr1 = 0x7C };
        NorStatusSnapshot written = await NorStatusRegisters.WriteAsync(profile, expected, desired, true, sim);
        Check(written == desired && sim.Commands.Where(c => c.Output[0] is 0x50 or 0x01)
                .Select(c => Convert.ToHexString(c.Output)).SequenceEqual(["50", "017C3A"]),
            "typed W25 write changes only the requested writable mask and verifies the complete snapshot");
        int writes = sim.Commands.Count(c => c.Output[0] == 0x01);
        await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, expected, desired, true, sim));
        Check(sim.Commands.Count(c => c.Output[0] == 0x01) == writes, "stale expected snapshot is rejected before status write");
        NorStatusSnapshot readonlyEdit = written with { Sr2 = (byte)(written.Sr2 ^ 0x02) };
        await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, written, readonlyEdit, true, sim));
        await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, written, desired, false, sim));
        Check(sim.Commands.Count(c => c.Output[0] == 0x01) == writes, "read-only edits and missing confirmation issue no status write");
    }

    private static void CheckGdCatalogSurface(ChipCatalog catalog)
    {
        ChipEntry chip = catalog.Chips.Single(c => c.Model == "GD25Q80C");
        Check(chip.ManualStatusTarget && chip.WritesAllowed && chip.NorStatusEditorProtocol is { Strategy: "gd25q80c-status-v1" },
            "GD25Q80C is a manually selected status target");
        Check(catalog.MatchNorJedecId([0xC8, 0x40, 0x14]).Count == 0,
            "shared C84014 does not auto-select the GD25Q80C suffix");
        NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, chip);
        Check(profile.Registers.Count == 2 && profile.Registers[0].EditableMask == 0xFC &&
            profile.Registers[1].EditableMask == 0x43 && profile.Registers[1].OneTimeMask == 0x04 &&
            profile.Registers.SelectMany(r => r.Fields).Single(f => f.Key == "BP").Mask == 0x7C &&
            profile.Registers[0].Fields.Single(field => field.Key == "WEL") is { Mask: 0x02, Editable: false } &&
            profile.Registers[0].Fields.Single(field => field.Key == "BUSY") is { Mask: 0x01, Editable: false },
            "GD editor exposes reviewed SRP/BP/CMP/QE fields, names read-only WEL/BUSY, and marks LB as OTP");
        foreach (Action<JsonObject> mutation in new Action<JsonObject>[]
        {
            root => Gd(root)["norStatusEditor"]!["registers"]![0]!["editableMask"] = "FF",
            root => Gd(root)["norStatusEditor"]!["registers"]![1]!["fields"]![3]!["editable"] = true,
            root => Gd(root)["norStatusEditor"]!["volatileWrite"] = true,
            root => Gd(root)["norStatusEditor"]!["manualTargetConfirmation"] = false,
            root => Gd(root)["idMatch"]![0]!["mask"] = "FFFF00"
        })
        {
            string path = Path.Combine(Path.GetTempPath(), "gd-status-" + Guid.NewGuid().ToString("N") + ".json");
            Expect<InvalidDataException>(() => Load(path, mutation));
        }
    }

    private static async Task CheckGdStatusWriteAsync(ChipCatalog catalog)
    {
        NorStatusProfile profile = NorStatusProfile.FromCatalog(catalog, catalog.Chips.Single(c => c.Model == "GD25Q80C"));
        var sim = new GdSimulation { Sr1 = 0x10, Sr2 = 0x46 };
        await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.ReadAsync(profile, sim));
        Check(sim.Commands.Count == 0, "GD marking confirmation gates status reads before target access");

        NorStatusSnapshot expected = await NorStatusRegisters.ReadAsync(profile, sim, manualTargetConfirmed: true);
        NorStatusSnapshot desired = expected with { Sr1 = 0x90, Sr2 = 0x46 };
        NorStatusSnapshot written = await NorStatusRegisters.WriteAsync(profile, expected, desired, true, sim,
            manualTargetConfirmed: true);
        Check(written == desired && sim.Commands.Where(c => c.Output[0] is 0x06 or 0x01)
                .Select(c => Convert.ToHexString(c.Output)).SequenceEqual(new[] { "06", "019046" }),
            "GD status write checks WEL, sends one combined two-byte WRSR frame, and verifies both registers");
        Check((written.Sr1 & 0x80) != 0 && (written.Sr2 & 0x05) == 0x04,
            "GD write can set SRP0 but refuses status-lock states and never changes the OTP lock bit");

        int writes = sim.Commands.Count(c => c.Output[0] == 0x01);
        await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, expected, desired, true, sim,
            manualTargetConfirmed: true));
        NorStatusSnapshot otpEdit = written with { Sr2 = (byte)(written.Sr2 ^ 0x04) };
        await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, written, otpEdit, true, sim,
            manualTargetConfirmed: true));
        var unconfirmed = new GdSimulation();
        await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, written, otpEdit, true, unconfirmed));
        Check(sim.Commands.Count(c => c.Output[0] == 0x01) == writes && unconfirmed.Commands.Count == 0,
            "stale snapshot, OTP edits and missing marking confirmation issue no status write");

        foreach (byte srp0 in new byte[] { 0x00, 0x01 })
        {
            var lockAttempt = new GdSimulation();
            NorStatusSnapshot lockExpected = new(0x10, 0x46, 0);
            NorStatusSnapshot lockDesired = lockExpected with
            {
                Sr1 = (byte)((lockExpected.Sr1 & ~0x80) | (srp0 == 0 ? 0 : 0x80)),
                Sr2 = (byte)(lockExpected.Sr2 | 0x01)
            };
            await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.WriteAsync(profile, lockExpected,
                lockDesired, true, lockAttempt, manualTargetConfirmed: true));
            Check(lockAttempt.Commands.Count == 0,
                "GD SRP1=1 power-down and permanent lock states are rejected before any bus access");
        }

        {
            var failed = new GdSimulation { Sr1 = 0x10, Sr2 = 0x46, Fault = "no-wel" };
            NorStatusSnapshot before = await NorStatusRegisters.ReadAsync(profile, failed, manualTargetConfirmed: true);
            NorStatusSnapshot change = before with { Sr1 = (byte)(before.Sr1 ^ 0x80) };
            NorStatusWriteException error = await ExpectAsync<NorStatusWriteException>(() =>
                NorStatusRegisters.WriteAsync(profile, before, change, true, failed, manualTargetConfirmed: true));
            Check(!error.RegistersMayHaveChanged && failed.Commands.Count(c => c.Output[0] == 0x01) == 0,
                "GD failed WEL preflight causes no WRSR frame and reports no register change");
        }
        {
            var failed = new GdSimulation { Sr1 = 0x10, Sr2 = 0x46, Fault = "busy" };
            NorStatusSnapshot before = await NorStatusRegisters.ReadAsync(profile, failed, manualTargetConfirmed: true);
            NorStatusSnapshot change = before with { Sr1 = (byte)(before.Sr1 ^ 0x80) };
            NorStatusWriteException error = await ExpectAsync<NorStatusWriteException>(() =>
                NorStatusRegisters.WriteAsync(profile, before, change, true, failed, manualTargetConfirmed: true));
            Check(error.RegistersMayHaveChanged && error.InnerException is TimeoutException &&
                failed.Commands.Count(c => c.Output[0] == 0x01) == 1 && failed.Commands.Count(c => c.Output[0] == 0x05) > 2,
                "GD WIP remains set through bounded polling; timeout is reported with uncertainty and no retry");
        }
        using (var cts = new CancellationTokenSource())
        {
            var canceled = new GdSimulation { Sr1 = 0x10, Sr2 = 0x46, OnBusyRead = cts.Cancel };
            NorStatusSnapshot before = await NorStatusRegisters.ReadAsync(profile, canceled, manualTargetConfirmed: true);
            NorStatusSnapshot change = before with { Sr1 = (byte)(before.Sr1 ^ 0x80) };
            NorStatusWriteCanceledException error = await ExpectAsync<NorStatusWriteCanceledException>(() =>
                NorStatusRegisters.WriteAsync(profile, before, change, true, canceled, cts.Token, manualTargetConfirmed: true));
            Check(error.RegistersMayHaveChanged && canceled.Commands.Count(c => c.Output[0] == 0x01) == 1,
                "cancellation during GD WIP polling reports uncertainty without retry");
        }
    }

    private static async Task CheckStatusWritesAsync(NorStatusProfile profile)
    {
        var sim = new Simulation { Sr1 = 0x68, Sr2 = 0x7A, Sr3 = 0x60 };
        NorStatusSnapshot all = await NorStatusRegisters.SetProtectionAsync(profile, NorProtectionMode.All, true, sim);
        Check(all == new NorStatusSnapshot(0x7C, 0x3A, 0x60) && all.IsAllProtected &&
            sim.Commands.Where(c => c.Output[0] is 0x50 or 0x01).Select(c => Convert.ToHexString(c.Output)).SequenceEqual(new[] { "50", "017C3A" }),
            "one volatile combined SR1/SR2 transaction changes BP/CMP only, retaining TB/SEC/QE/LB/DRV and avoiding intermediate protection");
        Check(sim.Commands.All(c => c.Settings == new SpiDebugSettings(Clock: 6)) &&
            !sim.Commands.Any(c => c.Output[0] is 0x06 or 0x31 or 0x11),
            "status write never invokes nonvolatile WREN, individual writes or SR3 programming");
        NorStatusSnapshot none = await NorStatusRegisters.SetProtectionAsync(profile, NorProtectionMode.None, true, sim);
        Check(none == new NorStatusSnapshot(0x60, 0x3A, 0x60) && none.IsUnprotected,
            "no-protection result preserves all unrelated bits and checks complete readback");
        int writes = sim.Commands.Count(c => c.Output[0] == 0x01);
        await NorStatusRegisters.SetProtectionAsync(profile, NorProtectionMode.None, true, sim);
        Check(sim.Commands.Count(c => c.Output[0] == 0x01) == writes, "an already matching protection state emits no write");
        foreach (Action<Simulation> fault in new Action<Simulation>[]
        {
            s => s.Sr1 = 1, s => s.Sr1 = 2, s => s.Sr1 = 0x80,
            s => s.Sr2 = 3, s => s.Sr2 = 0x82, s => s.Sr2 = 0,
            s => s.Sr3 |= 4
        })
        {
            var blocked = new Simulation(); fault(blocked);
            await ExpectAsync<NotSupportedException>(() => NorStatusRegisters.SetProtectionAsync(profile, NorProtectionMode.All, true, blocked));
            Check(!blocked.Commands.Any(c => c.Output[0] is 0x50 or 0x01), "busy/WEL/unknown-bit/SRL/SUS/WPS/wrong-QE states fail before enabling volatile writes");
        }
        foreach (string fault in new[] { "ignore-status", "alter-QE", "alter-SR3", "status-transport" })
        {
            var failed = new Simulation { Fault = fault };
            NorStatusWriteException error = await ExpectAsync<NorStatusWriteException>(() =>
                NorStatusRegisters.SetProtectionAsync(profile, NorProtectionMode.All, true, failed));
            Check(error.RegistersMayHaveChanged && failed.Commands.Count(c => c.Output[0] == 0x01) == 1,
                "ignored writes, changed unrelated bits and unknown write completion report register uncertainty without retry");
        }
        var rejected = new Simulation();
        await ExpectAsync<InvalidOperationException>(() => NorStatusRegisters.SetProtectionAsync(profile, NorProtectionMode.All, false, rejected));
        Check(rejected.Commands.Count == 0, "no confirmation means no bus access");
        var wrongId = new Simulation { Id = [0xEF, 0x40, 0x18] };
        await ExpectAsync<IOException>(() => NorStatusRegisters.ReadAsync(profile, wrongId));
        var shortResponse = new Simulation { ShortStatus = true };
        await ExpectAsync<IOException>(() => NorStatusRegisters.ReadAsync(profile, shortResponse));
        var cancelled = new Simulation();
        using var cts = new CancellationTokenSource();
        cancelled.AfterStatusWrite = () => cts.Cancel();
        NorStatusWriteCanceledException cancellation = await ExpectAsync<NorStatusWriteCanceledException>(() =>
            NorStatusRegisters.SetProtectionAsync(profile, NorProtectionMode.All, true, cancelled, cts.Token));
        Check(cancellation.RegistersMayHaveChanged && cancellation.CancellationToken == cts.Token,
            "status-write cancellation retains its register uncertainty and token");
    }

    private static async Task CheckAutomaticAsync(NorProgramProfile profile)
    {
        byte[] data = Enumerable.Range(0, 8192).Select(i => i % 257 == 0 ? (byte)0xFF : (byte)(i * 13)).ToArray();
        var sim = new Simulation();
        Array.Fill(sim.Memory, (byte)0x00);
        using var image = new MemoryStream([0xCC, .. data, 0xCC]);
        sim.OnId = () => { image.Position = 1; image.WriteByte(0xAA); };
        var progress = new ProgressRecorder();
        NorAutoProgramPlan plan = Plan(profile, data, 4096);
        long done = await NorAutoProgrammer.ExecuteAsync(plan, image, 1, sim, sim, progress);
        Check(sim.Commands[0].Output.SequenceEqual(new byte[] { 0x9F, 0xFF, 0xFF, 0xFF }) &&
            sim.Commands[0].InputLength == 4 && sim.Commands[0].Settings?.Clock == profile.ClockIndex,
            "automatic fresh ID uses the complete full-duplex JEDEC frame and discards its first response byte");
        Check(done == data.Length && sim.Memory.AsSpan(4096, data.Length).SequenceEqual(data) &&
            sim.Memory.AsSpan(0, 4096).ToArray().All(v => v == 0) && sim.Memory[12288] == 0 &&
            sim.ErasedAddresses.SequenceEqual(new[] { 4096, 8192 }) && progress.Values.SequenceEqual(new long[] { 4096, 8192 }),
            "automatic flow freezes the digest-confirmed input, erases/programs/verifies exact units and leaves surrounding bytes unchanged");
        int calls = sim.Commands.Count;
        await ExpectAsync<InvalidOperationException>(() => NorAutoProgrammer.ExecuteAsync(plan, new MemoryStream(data), 0, sim, sim));
        Check(sim.Commands.Count == calls, "auto plans are single use");
        Expect<ArgumentOutOfRangeException>(() => Plan(profile, data, 1));
        Expect<ArgumentOutOfRangeException>(() => Plan(profile, [0], 0));
        Expect<InvalidOperationException>(() => NorAutoProgramPlan.Create(profile, 0, 8192, profile.EraseOperations[0], Digest(data), false));
        var invalidDigest = NorAutoProgramPlan.Create(profile, 0, 8192, profile.EraseOperations[0], new string('0', 64), true);
        using var wrongImage = new MemoryStream(data, writable: false);
        await ExpectAsync<InvalidDataException>(() => NorAutoProgrammer.ExecuteAsync(invalidDigest, wrongImage, 0, sim, sim));
        Check(sim.Commands.Count == calls, "image digest mismatch fails before target access");
    }

    private static async Task CheckAutomaticFailuresAsync(NorProgramProfile profile)
    {
        byte[] data = Enumerable.Repeat((byte)0x42, 8192).ToArray();
        foreach (string fault in new[] { "wrong-id", "short-id", "blank-id", "zero-id", "wel", "erase-transport", "second-erase", "program-readback", "final-ff" })
        {
            var sim = new Simulation { Fault = fault };
            if (fault == "wrong-id") sim.Id = [0xEF, 0x40, 0x18];
            if (fault == "blank-id") sim.Id = [0xFF, 0xFF, 0xFF];
            if (fault == "zero-id") sim.Id = [0, 0, 0];
            byte[] input = fault == "final-ff" ? Enumerable.Repeat((byte)0xFF, 8192).ToArray() : data;
            using var image = new MemoryStream(input, writable: false);
            NorAutoProgrammingException error = await ExpectAsync<NorAutoProgrammingException>(() =>
                NorAutoProgrammer.ExecuteAsync(Plan(profile, input), image, 0, sim, sim));
            long expectedChanged = fault.EndsWith("-id", StringComparison.Ordinal) || fault == "wel" ? 0 : fault == "second-erase" ? 8192 : 4096;
            long expectedVerified = fault == "second-erase" ? 4096 : 0;
            Check(error.State.PossiblyChangedBytes == expectedChanged && error.State.VerifiedBytes == expectedVerified,
                "automatic failures distinguish unchanged gates, possibly erased units and fully verified prior units");
            if (fault.EndsWith("-id", StringComparison.Ordinal))
                Check(sim.Commands.Count == 1 && sim.ErasedAddresses.Count == 0,
                    "invalid or short fresh-ID frames stop before WREN and erase");
        }
        var cancelled = new Simulation();
        using var cts = new CancellationTokenSource();
        cancelled.OnErase = () => cts.Cancel();
        using var source = new MemoryStream(data, writable: false);
        NorAutoProgrammingCanceledException cancel = await ExpectAsync<NorAutoProgrammingCanceledException>(() =>
            NorAutoProgrammer.ExecuteAsync(Plan(profile, data), source, 0, cancelled, cancelled, token: cts.Token));
        Check(cancel.State.PossiblyChangedBytes == 4096 && cancel.State.VerifiedBytes == 0,
            "cancellation during erase reports the sent unit as possibly changed");
    }

    private static NorAutoProgramPlan Plan(NorProgramProfile profile, byte[] data, long address = 0)
        => NorAutoProgramPlan.Create(profile, address, data.Length, profile.EraseOperations.Single(e => e.SizeBytes == 4096), Digest(data), true);
    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static ChipEntry W25(ChipCatalog catalog) => catalog.Chips.Single(c => c.Key == "winbond-w25q64jvssiq");
    private static NorStatusProfile Status(ChipCatalog catalog) => NorStatusProfile.FromCatalog(catalog, W25(catalog));
    private static JsonNode Nor(JsonObject root) => root["chips"]!.AsArray().Single(c => c!["norStatus"] is not null)!;
    private static JsonNode Gd(JsonObject root) => root["chips"]!.AsArray().Single(c => c!["model"]!.GetValue<string>() == "GD25Q80C")!;
    private static ChipCatalog Load(string path, Action<JsonObject>? mutate = null)
    {
        JsonObject root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "chips.json")))!.AsObject();
        mutate?.Invoke(root); File.WriteAllText(path, root.ToJsonString()); return ChipCatalog.Load(path);
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("NOR advanced check failed: " + message);
    }
    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; } throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T error) { return error; } throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private sealed class ProgressRecorder : IProgress<long>
    {
        public List<long> Values { get; } = [];
        public void Report(long value) => Values.Add(value);
    }
    private sealed record Call(byte[] Output, int InputLength, SpiDebugSettings? Settings);
    private sealed class GdSimulation : IProgrammerSpiDebugger
    {
        public bool CanDebugSpi => true;
        public byte Sr1 { get; set; }
        public byte Sr2 { get; set; }
        public string? Fault { get; init; }
        public Action? OnBusyRead { get; init; }
        public List<Call> Commands { get; } = [];
        private bool writeIssued;
        private int busyReads;

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Commands.Add(new(output.ToArray(), inputLength, settings));
            Check(kind == (inputLength > 0 ? SpiTransferKind.FullDuplex : SpiTransferKind.Write), "GD SPI kind matches transaction framing");
            byte[] response = [];
            switch (output[0])
            {
                case 0x9F: response = [0xC8, 0x40, 0x14]; break;
                case 0x05:
                    if (writeIssued && (Fault == "busy" || OnBusyRead is not null))
                    {
                        busyReads++;
                        response = [(byte)(Sr1 | 1)];
                        OnBusyRead?.Invoke();
                    }
                    else response = [Sr1];
                    break;
                case 0x35: response = [Sr2]; break;
                case 0x06:
                    if (Fault != "no-wel") Sr1 |= 2;
                    break;
                case 0x01:
                    Check(output.Length == 3 && (Sr1 & 3) == 2, "GD WRSR requires WEL and an atomic two-byte payload");
                    writeIssued = true;
                    Sr1 = (byte)(output[1] & ~0x02);
                    Sr2 = output[2];
                    break;
                default: throw new InvalidOperationException($"unexpected GD status opcode {output[0]:X2}");
            }
            if (kind == SpiTransferKind.FullDuplex)
            {
                Check(inputLength == output.Length && output[^1] == 0xFF, "GD ID/register transactions use a full-duplex FF clock frame");
                byte[] frame = Enumerable.Repeat((byte)0xFF, output.Length).ToArray();
                response.CopyTo(frame, frame.Length - response.Length);
                response = frame;
            }
            return Task.FromResult(response);
        }
    }
    private sealed class Simulation : IProgrammerSpiDebugger, IProgrammerNorMemoryReader
    {
        public bool CanDebugSpi => true;
        public bool CanReadNorMemory => true;
        public byte[] Memory { get; } = Enumerable.Repeat((byte)0xFF, 1 << 20).ToArray();
        public byte[] Id { get; set; } = [0xEF, 0x40, 0x17];
        public byte Sr1 { get; set; }
        public byte Sr2 { get; set; } = 2;
        public byte Sr3 { get; set; } = 0x60;
        public string? Fault { get; init; }
        public bool ShortStatus { get; init; }
        public Action? OnId { get; set; }
        public Action? OnErase { get; set; }
        public Action? AfterStatusWrite { get; set; }
        public List<Call> Commands { get; } = [];
        public List<int> ErasedAddresses { get; } = [];
        private bool volatileEnabled;
        private bool programmed;
        private int readsAfterErase;

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Commands.Add(new(output.ToArray(), inputLength, settings));
            Check(inputLength == 0 ? kind == SpiTransferKind.Write : kind == SpiTransferKind.FullDuplex,
                "SPI kind matches transaction framing");
            if (kind == SpiTransferKind.FullDuplex)
                Check(inputLength == output.Length && output[^1] == 0xFF &&
                    (output[0] == 0x9F ? output.Length == 4 : output.Length == 2),
                    "NOR status reads use a full-duplex command-plus-fill frame");
            byte[] response = [];
            switch (output[0])
            {
                case 0x9F:
                    OnId?.Invoke(); OnId = null;
                    if (Fault == "short-id") return Task.FromResult(new byte[] { 0xFF, 0xEF, 0x40 });
                    response = Id;
                    break;
                case 0x05: response = ShortStatus ? [] : [Sr1]; break;
                case 0x35: response = [Sr2]; break;
                case 0x15: response = [Sr3]; break;
                case 0x50: volatileEnabled = true; break;
                case 0x01:
                    Check(volatileEnabled && output.Length == 3 && (Sr1 & 3) == 0, "combined volatile write has no normal WEL or split status update");
                    volatileEnabled = false;
                    if (Fault != "ignore-status") { Sr1 = output[1]; Sr2 = output[2]; }
                    if (Fault == "alter-QE") Sr2 ^= 2;
                    if (Fault == "alter-SR3") Sr3 ^= 0x20;
                    AfterStatusWrite?.Invoke();
                    if (Fault == "status-transport") throw new IOException("status write completion unknown");
                    break;
                case 0x06: if (Fault != "wel") Sr1 |= 2; break;
                case 0x20:
                    Check((Sr1 & 3) == 2, "erase requires WEL");
                    int erase = Address(output);
                    Array.Fill(Memory, (byte)0xFF, erase, 4096);
                    ErasedAddresses.Add(erase); Sr1 &= 0xFD; readsAfterErase = 0;
                    OnErase?.Invoke();
                    if (Fault == "erase-transport" || Fault == "second-erase" && ErasedAddresses.Count == 2) throw new IOException("erase completion unknown");
                    break;
                case 0x02:
                    int address = Address(output);
                    Check((Sr1 & 3) == 2 && address / 256 == (address + output.Length - 5) / 256, "page write requires WEL and does not wrap");
                    for (int i = 4; i < output.Length; i++) Memory[address + i - 4] &= output[i];
                    Sr1 &= 0xFD; programmed = true;
                    break;
                default: throw new InvalidOperationException($"unexpected NOR command {output[0]:X2}");
            }
            if (kind == SpiTransferKind.FullDuplex && !ShortStatus)
            {
                byte[] frame = Enumerable.Repeat((byte)0xFF, output.Length).ToArray();
                response.CopyTo(frame, frame.Length - response.Length);
                response = frame;
            }
            return Task.FromResult(response);
        }

        public Task<byte[]> ReadNorMemoryAsync(NorReadCommand command, uint address, int length, CancellationToken token = default, byte clock = 7)
        {
            token.ThrowIfCancellationRequested();
            byte[] data = Memory.AsSpan((int)address, length).ToArray();
            if (Fault == "program-readback" && programmed) data[0] ^= 1;
            if (Fault == "final-ff" && ++readsAfterErase >= 3) data[0] = 0;
            return Task.FromResult(data);
        }
        private static int Address(byte[] output) => output[1] << 16 | output[2] << 8 | output[3];
    }
}
