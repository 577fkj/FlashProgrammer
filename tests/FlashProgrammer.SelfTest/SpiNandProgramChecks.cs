using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class SpiNandProgramChecks
{
    private const string Binding = "offline-adapter:0";
    private const string Target = "offline-physical-chip-A";

    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "spi-nand-program-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "chips.json");
            ChipCatalog catalog = Load(path);
            SpiNandProgramProfile profile = Profile(catalog);
            Expect<ArgumentException>(() => SpiNandProgramProfile.FromCatalog(Load(path), catalog.Chips.Single(c => c.Bus == "SPI_NAND")));
            foreach (Action<JsonObject> mutate in new Action<JsonObject>[]
            {
                root => Nand(root)["nand"]!.AsObject().Remove("programming"),
                root => Nand(root)["nand"]!["badBlocks"]!["lut"]!["dummyBytes"] = 0,
                root => Nand(root)["nand"]!["ecc"]!["strengthBits"] = 4,
                root => Nand(root)["idMatch"]![0]!["value"] = "EFAA22"
            }) Expect<NotSupportedException>(() => Profile(Load(path, mutate)));
            Expect<InvalidDataException>(() => Load(path, root =>
                Nand(root)["nand"]!["badBlocks"]!["markers"]![1]!["length"] = 2));
            Expect<InvalidDataException>(() => Load(path, root =>
                Nand(root)["nand"]!["programming"]!["lutUnusedEntry"] = "FFFFFFFF"));

            await CheckMapAndPlansAsync(profile, path);
            await CheckProgramEraseAndReadChecksAsync(profile);
            await CheckPreflightGatesAsync(profile);
            await CheckFailureRangesAndNoRetriesAsync(profile, path);
            await CheckProtectionAndDiagnosticReadsAsync(profile);
            await CheckFixedLogicalProgrammingAsync(profile);
            Console.WriteLine("PASS: SPI NAND exact layout, asserted factory BBT, bindings, single-use plans, frozen input, erase/blank, ordered full-page programming, WEL/BUSY/failure/ECC and modification ranges");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task CheckFixedLogicalProgrammingAsync(SpiNandProgramProfile profile)
    {
        var sim = new Simulation(); sim.MainMarkers[1] = 0;
        SpiNandBadBlockMap map = await CaptureAsync(profile, sim);
        byte[] data = Enumerable.Range(0, (int)(2 * profile.BlockBytes)).Select(i => (byte)(i / profile.BlockBytes + i * 7)).ToArray();
        var plan = SpiNandLogicalOperationPlan.CreateProgram(profile, map, Binding, Target, 0, data.Length, Digest(data), true);
        Check(plan.Mapping.Segments.Select(segment => segment.DeviceAddress).SequenceEqual(new long[] { 0, 2 * profile.BlockBytes }),
            "logical program freezes the same ascending good-block mapping as logical read");
        Expect<ArgumentOutOfRangeException>(() => SpiNandLogicalOperationPlan.CreateErase(profile, map, Binding, Target, 2, profile.BlockBytes, true));
        Expect<InvalidOperationException>(() => SpiNandLogicalOperationPlan.CreateErase(profile, map, Binding, Target, 0, profile.BlockBytes, false));
        using var source = new MemoryStream(data.ToArray());
        sim.OnFirstId = () => { source.Position = profile.BlockBytes + 10; source.WriteByte((byte)(data[profile.BlockBytes + 10] ^ 0xFF)); };
        sim.Calls.Clear();
        var progress = new ProgressRecorder();
        SpiNandOperationResult result = await SpiNandLogicalProgrammer.ProgramAsync(plan, source, 0, Binding, Target, sim, progress);
        Check(result == new SpiNandOperationResult(data.Length, 2, 128) && sim.ErasedBlocks.SequenceEqual(new[] { 0, 2 }) &&
            progress.Values.Last() == data.Length && !sim.ProgrammedPages.Any(page => page / 64 == 1),
            "fixed logical image erases/programs/verifies only the predetermined good blocks");
        using var readback = new MemoryStream();
        await SpiNandDiagnostics.ReadLogicalMainAsync(plan.Mapping, readback, sim);
        Check(readback.ToArray().SequenceEqual(data), "a continuous logical image round-trips across factory bad blocks with the identical mapping and owned whole-image snapshot");
        using var repeatedImage = new MemoryStream(data, writable: false);
        await ExpectAsync<InvalidOperationException>(() => SpiNandLogicalProgrammer.ProgramAsync(plan, repeatedImage, 0, Binding, Target, sim));

        var erase = SpiNandLogicalOperationPlan.CreateErase(profile, map, Binding, Target, 0, data.Length, true);
        await SpiNandLogicalProgrammer.EraseAsync(erase, Binding, Target, sim);
        using var blank = new MemoryStream();
        await SpiNandDiagnostics.ReadLogicalMainAsync(erase.Mapping, blank, sim);
        Check(blank.ToArray().All(value => value == 0xFF), "logical erase reuses the same fixed mapped physical erase and main blank verification");

        var mismatch = SpiNandLogicalOperationPlan.CreateProgram(profile, map, Binding, Target, 0, data.Length, new string('0', 64), true);
        sim.Calls.Clear();
        await ExpectAsync<InvalidDataException>(() => SpiNandLogicalProgrammer.ProgramAsync(mismatch, source, 0, Binding, Target, sim));
        Check(sim.Calls.Count == 0, "the complete logical image digest is checked before the first hardware/erase call");
        var binding = SpiNandLogicalOperationPlan.CreateErase(profile, map, Binding, Target, 0, data.Length, true);
        await ExpectAsync<InvalidOperationException>(() => SpiNandLogicalProgrammer.EraseAsync(binding, "other", Target, sim));

        sim = new Simulation(); sim.MainMarkers[1] = 0;
        map = await CaptureAsync(profile, sim); sim.Calls.Clear(); sim.SpareMarkers[2] = [0, 0xFF];
        var failPlan = SpiNandLogicalOperationPlan.CreateProgram(profile, map, Binding, Target, 0, data.Length, Digest(data), true);
        using var stable = new MemoryStream(data, writable: false);
        var failed = await ExpectAsync<SpiNandLogicalProgrammingException>(() =>
            SpiNandLogicalProgrammer.ProgramAsync(failPlan, stable, 0, Binding, Target, sim));
        Check(failed.State.VerifiedBytes == profile.BlockBytes && failed.State.PossiblyChangedRanges is [{ Address: 0, Length: 131072 }] &&
            failed.State.OperationLogicalAddress == profile.BlockBytes && sim.ErasedBlocks.SequenceEqual(new[] { 0 }),
            "a newly bad mapped block stops without remapping and preserves the verified logical prefix and actual changed device range");

        sim = new Simulation(); sim.MainMarkers[1] = 0; map = await CaptureAsync(profile, sim);
        using var cancel = new CancellationTokenSource();
        sim.OnProgram = page => { if (page == 128) cancel.Cancel(); };
        var cancelledPlan = SpiNandLogicalOperationPlan.CreateProgram(profile, map, Binding, Target, 0, data.Length, Digest(data), true);
        var cancelled = await ExpectAsync<SpiNandLogicalProgrammingCanceledException>(() =>
            SpiNandLogicalProgrammer.ProgramAsync(cancelledPlan, stable, 0, Binding, Target, sim, token: cancel.Token));
        Check(cancelled.State.VerifiedBytes == profile.BlockBytes && cancelled.State.PossiblyChangedRanges is
            [{ Address: 0, Length: 131072 }, { Address: 262144, Length: 131072 }] &&
            sim.ErasedBlocks.SequenceEqual(new[] { 0, 2 }) && sim.ProgrammedPages.Last() == 128,
            "logical cancellation records noncontiguous physical ranges, not a false contiguous span, and never retries in a new block");
    }

    private static async Task CheckProtectionAndDiagnosticReadsAsync(SpiNandProgramProfile profile)
    {
        var sim = new Simulation { Protection = 0x7C };
        SpiNandProtectionState state = await SpiNandProtection.ReadAsync(profile.ReadProfile, sim);
        Check(state.IsAllProtected && !state.IsUnprotected && state.CanChange, "power-up A0=7C is All protected and volatile BP-change eligible");
        int calls = sim.Calls.Count;
        await ExpectAsync<InvalidOperationException>(() => SpiNandProtection.SetAsync(profile, SpiNandProtectionMode.None, 0x7C, false, sim));
        Check(sim.Calls.Count == calls, "unconfirmed BP write is rejected before SPI");
        await ExpectAsync<InvalidOperationException>(() => SpiNandProtection.SetAsync(profile, SpiNandProtectionMode.None, 0, true, sim));
        state = await SpiNandProtection.SetAsync(profile, SpiNandProtectionMode.None, 0x7C, true, sim);
        Check(state.Protection == 0x04 && state.IsUnprotected && sim.Calls.Count(c => c.Output[0] == 0x1F) == 1 &&
            sim.Calls.Last(c => c.Output[0] == 0x1F).Output.SequenceEqual(new byte[] { 0x1F, 0xA0, 0x04 }) &&
            !sim.Calls.Any(c => c.Output[0] is 0x06 or 0xA1), "BP-only None preserves TB=1, uses volatile status write without WREN or OTP LUT writes");
        SpiNandBadBlockMap map = await CaptureAsync(profile, sim);
        var erase = SpiNandOperationPlan.CreateErase(profile, map, Binding, Target, 0, profile.BlockBytes, true);
        await SpiNandProgrammer.EraseAsync(erase, Binding, Target, sim);
        Check(sim.ErasedBlocks.SequenceEqual(new[] { 0 }), "TB-only A0=04 no longer incorrectly blocks an unprotected erase");
        state = await SpiNandProtection.SetAsync(profile, SpiNandProtectionMode.All, 0x04, true, sim);
        Check(state.Protection == 0x7C && state.IsAllProtected, "All protection preserves TB and sets only BP[3:0]");
        foreach (byte locked in new byte[] { 0x80, 1, 2 })
        {
            sim = new Simulation { Protection = locked };
            await ExpectAsync<NotSupportedException>(() => SpiNandProtection.SetAsync(profile, SpiNandProtectionMode.All, locked, true, sim));
            Check(!sim.Calls.Any(c => c.Output[0] == 0x1F), "SRP and WP-E are preserved and never silently cleared");
        }
        sim = new Simulation { Configuration = 0x38 };
        await ExpectAsync<NotSupportedException>(() => SpiNandProtection.SetAsync(profile, SpiNandProtectionMode.All, 0, true, sim));
        sim = new Simulation { Id = [0xEF, 0xAA, 0x22] };
        await ExpectAsync<IOException>(() => SpiNandProtection.SetAsync(profile, SpiNandProtectionMode.All, 0, true, sim));
        Check(!sim.Calls.Any(c => c.Output[0] == 0x1F), "fresh ID mismatch prevents feature writes");
        sim = new Simulation { Fault = "ignore-feature" };
        await ExpectAsync<IOException>(() => SpiNandProtection.SetAsync(profile, SpiNandProtectionMode.All, 0, true, sim));

        sim = new Simulation();
        sim.SpareMarkers[0] = [0x12, 0x34]; sim.EccByPage[0] = 0x20;
        using var raw = new MemoryStream();
        SpiNandReadResult dump = await SpiNandDiagnostics.ReadPagesAsync(profile.ReadProfile, 0, 1, raw, true, sim);
        Check(dump == new SpiNandReadResult(2112, 1, 0) && raw.ToArray()[2048] == 0x12 && raw.ToArray()[2049] == 0x34 &&
            sim.Configuration == 0x18 && sim.Calls.Where(c => c.Output[0] == 0x1F).Select(c => c.Output[2]).SequenceEqual(new byte[] { 0x08, 0x18 }),
            "raw device-visible page dump includes complete OOB, ignores disabled ECC flags and restores original configuration");
        sim = new Simulation();
        using var cancelled = new CancellationTokenSource();
        sim.OnFeatureWrite = () => cancelled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => SpiNandDiagnostics.ReadPagesAsync(profile.ReadProfile, 0, 1, new MemoryStream(), true, sim, token: cancelled.Token));
        Check(sim.Configuration == 0x18, "raw cancellation after disabling ECC still restores B0 with an uncancelled cleanup token");
        sim = new Simulation { Fault = "restore-feature" };
        await ExpectAsync<IOException>(() => SpiNandDiagnostics.ReadPagesAsync(profile.ReadProfile, 0, 1, new MemoryStream(), true, sim));
        sim = new Simulation { ShortResponseOpcode = 0x03 };
        await ExpectAsync<IOException>(() => SpiNandDiagnostics.ReadPagesAsync(profile.ReadProfile, 0, 1, new MemoryStream(), true, sim));
        Check(sim.Configuration == 0x18, "raw short read fails without bypassing configuration restoration");
        sim = new Simulation(); sim.EccByPage[0] = 0x20;
        await ExpectAsync<IOException>(() => SpiNandDiagnostics.ReadPagesAsync(profile.ReadProfile, 0, 1, new MemoryStream(), false, sim));
        Check(!sim.Calls.Any(c => c.Output[0] == 0x1F), "ECC-enabled page/OOB dump never changes features and rejects uncorrectable data");

        byte[] lut = new byte[80]; lut[0] = 0x80; lut[1] = 2; lut[2] = 3; lut[3] = 0xFF;
        lut[4] = 0xC0; lut[5] = 7; lut[7] = 9;
        var links = SpiNandDiagnostics.DecodeLut(lut);
        Check(links[0] is { Enabled: true, Invalid: false, LogicalBlock: 2, PhysicalBlock: 1023 } &&
            links[1] is { Enabled: true, Invalid: true, LogicalBlock: 7, PhysicalBlock: 9 }, "LUT decodes BE16 addresses plus enable/invalid flags");
        lut[0] = 0x40; Expect<InvalidDataException>(() => SpiNandDiagnostics.DecodeLut(lut));
        Expect<InvalidDataException>(() => SpiNandDiagnostics.DecodeLut(new byte[79]));
        sim = new Simulation(); sim.MainMarkers[1] = 0;
        map = await CaptureAsync(profile, sim);
        var plan = SpiNandLogicalReadPlan.Create(profile, map, Binding, Target, profile.BlockBytes - 4, 8);
        Check(plan.CapacityBytes == 1023 * profile.BlockBytes && plan.Segments is
            [{ DeviceAddress: 131068, Length: 4 }, { DeviceAddress: 262144, Length: 4 }],
            "logical plan fixes offsets across a known bad block before any read");
        Expect<InvalidOperationException>(() => SpiNandLogicalReadPlan.Create(profile, map, "other", Target, 0, 1));
        Expect<ArgumentOutOfRangeException>(() => SpiNandLogicalReadPlan.Create(profile, map, Binding, Target, plan.CapacityBytes, 1));
        sim.MainMarkers[2] = 0x22;
        using var logical = new MemoryStream();
        var result = await SpiNandDiagnostics.ReadLogicalMainAsync(plan, logical, sim);
        Check(result.BytesWritten == 8 && logical.ToArray()[4] == 0x22,
            "logical read follows the precomputed device address rather than recomputing factory markers from used main bytes");
        sim.SpareMarkers[2] = [0, 0xFF];
        await ExpectAsync<IOException>(() => SpiNandDiagnostics.ReadLogicalMainAsync(plan, new MemoryStream(), sim));
        sim.SpareMarkers[2] = [0xFF, 0];
        using var oob1Data = new MemoryStream();
        SpiNandReadResult oob1Read = await SpiNandDiagnostics.ReadLogicalMainAsync(plan, oob1Data, sim);
        Check(oob1Read.BytesWritten == 8, "logical reads accept non-FF OOB[1] while checking the documented OOB[0] marker");
        sim.SpareMarkers.Clear(); sim.EccByPage[128] = 0x20;
        SpiNandReadException ecc = await ExpectAsync<SpiNandReadException>(() => SpiNandDiagnostics.ReadLogicalMainAsync(plan, new MemoryStream(), sim));
        Check(ecc.BytesWritten == 4 && ecc.FailingPage == 128, "logical ECC error reports already emitted prefix without jumping to another block");
        sim.EccByPage.Clear(); sim.ShortResponseOpcode = 0x03;
        await ExpectAsync<IOException>(() => SpiNandDiagnostics.ReadLogicalMainAsync(plan, new MemoryStream(), sim));
        sim.ShortResponseOpcode = null; sim.Lut[0] = 0x80; sim.Lut[3] = 1;
        await ExpectAsync<NotSupportedException>(() => SpiNandDiagnostics.ReadLogicalMainAsync(plan, new MemoryStream(), sim));
        Check(!sim.Calls.Any(c => c.Output[0] == 0xA1), "logical read inspects LUT but never writes OTP mapping links");
    }

    private static async Task CheckMapAndPlansAsync(SpiNandProgramProfile profile, string path)
    {
        var sim = new Simulation();
        await ExpectAsync<InvalidOperationException>(() => SpiNandProgrammer.CaptureBadBlockMapAsync(profile, Binding, Target, false, sim));
        await ExpectAsync<InvalidOperationException>(() => SpiNandProgrammer.CaptureBadBlockMapAsync(profile, "", Target, true, sim));
        Check(sim.Calls.Count == 0, "unasserted factory marker history fails before SPI access");
        sim.MainMarkers[1] = 0;
        sim.SpareMarkers[2] = [0xFF, 0];
        sim.SpareMarkers[5] = [0, 0xFF];
        sim.EccByPage[3 * 64] = 0x20;
        sim.EccByPage[4 * 64] = 0x10;
        var progress = new ProgressRecorder();
        SpiNandBadBlockMap map = await SpiNandProgrammer.CaptureBadBlockMapAsync(profile, Binding, Target, true, sim, progress);
        Check(map.Markers.Count == 1024 && map.BadBlockCount == 4 && map.Markers[1].Main0 == 0 &&
            map.Markers[2].Spare0 == 0xFF && map.Markers[5].Spare0 == 0 &&
            map.Markers[3].EccStatus == 0x20 && map.FactoryMarkersIntactConfirmed &&
            map.Origin == SpiNandBadBlockMapOrigin.FactoryMarkerScanBeforeFirstModification && progress.Values.Last() == 1024,
            "the map counts only main[0]/OOB[0] factory markers plus nonclean ECC; OOB[1] is not a marker");
        Check(sim.Calls.Where(c => c.Output[0] == 0x13).Select(c => Row(c.Output)).SequenceEqual(Enumerable.Range(0, 1024).Select(b => b * 64)),
            "factory scanning reads every block's first page only");
        Check(!sim.Calls.Any(c => c.Output[0] is 0x06 or 0x02 or 0x10 or 0xD8 or 0x1F or 0xA1),
            "map capture never programs, erases, unprotects, changes ECC/features or writes LUT");
        using var json = new MemoryStream();
        map.Save(json);
        json.Position = 0;
        SpiNandBadBlockMap loaded = SpiNandBadBlockMap.Load(json);
        Check(loaded.Markers.SequenceEqual(map.Markers) && loaded.DeviceBinding == Binding && loaded.TargetLabel == Target,
            "system JSON round-trips the complete physical-target binding and marker records");
        JsonObject edited = JsonNode.Parse(json.ToArray())!.AsObject();
        edited["FactoryMarkersIntactConfirmed"] = false;
        using var invalid = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(edited.ToJsonString()));
        Expect<InvalidDataException>(() => SpiNandBadBlockMap.Load(invalid));
        JsonObject staleMap = JsonNode.Parse(json.ToArray())!.AsObject();
        staleMap["Version"] = 1;
        using var stale = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(staleMap.ToJsonString()));
        Expect<InvalidDataException>(() => SpiNandBadBlockMap.Load(stale));
        Expect<InvalidOperationException>(() => SpiNandOperationPlan.CreateErase(profile, loaded, "other", Target, 0, profile.BlockBytes, true));
        Expect<InvalidOperationException>(() => SpiNandOperationPlan.CreateErase(profile, loaded, Binding, "other", 0, profile.BlockBytes, true));
        Expect<InvalidOperationException>(() => SpiNandOperationPlan.CreateErase(Profile(Load(path, root =>
            Nand(root)["clockHz"] = 2_000_000)), loaded, Binding, Target, 0, profile.BlockBytes, true));
        Expect<InvalidOperationException>(() => SpiNandOperationPlan.CreateErase(profile, loaded, Binding, Target, profile.BlockBytes, profile.BlockBytes, true));
        Expect<InvalidOperationException>(() => SpiNandOperationPlan.CreateErase(profile, loaded, Binding, Target, 0, profile.BlockBytes, false));
        Expect<ArgumentOutOfRangeException>(() => SpiNandOperationPlan.CreateErase(profile, loaded, Binding, Target, 2048, profile.BlockBytes, true));
        Expect<ArgumentOutOfRangeException>(() => SpiNandOperationPlan.CreateErase(profile, loaded, Binding, Target, 0, profile.PageBytes, true));
        Expect<ArgumentException>(() => SpiNandOperationPlan.CreateProgram(profile, loaded, Binding, Target, 0, profile.BlockBytes, "invalid", true));
    }

    private static async Task CheckProgramEraseAndReadChecksAsync(SpiNandProgramProfile profile)
    {
        var sim = new Simulation { BusyReadsPerOperation = 1 };
        SpiNandBadBlockMap map = await CaptureAsync(profile, sim);
        sim.Calls.Clear();
        byte[] data = Enumerable.Range(0, (int)profile.BlockBytes).Select(i => (byte)((i * 17) ^ (i >> 8))).ToArray();
        using var source = new MemoryStream([0xEE, .. data, 0xEE]);
        var plan = SpiNandOperationPlan.CreateProgram(profile, map, Binding, Target, 0, profile.BlockBytes, Digest(data), true);
        sim.OnFirstId = () => { source.Position = 1; source.WriteByte(0xFF); };
        var progress = new ProgressRecorder();
        SpiNandOperationResult result = await SpiNandProgrammer.ProgramAsync(plan, source, 1, Binding, Target, sim, progress);
        Check(result == new SpiNandOperationResult(profile.BlockBytes, 1, 64) && progress.Values.Last() == profile.BlockBytes &&
            sim.MainBytes(0, (int)profile.BlockBytes).SequenceEqual(data), "an owned digest-checked snapshot programs the complete explicitly erased main-area block");
        Check(sim.ProgrammedPages.SequenceEqual(Enumerable.Range(0, 64)) && sim.ErasedBlocks.SequenceEqual(new[] { 0 }) &&
            sim.Calls.Count(c => c.Output[0] == 0x06) == 65 &&
            sim.Calls.Where(c => c.Output[0] == 0x02).All(c => c.Output.Length == 2051 && c.Output[1] == 0 && c.Output[2] == 0) &&
            sim.Calls.All(c => c.Output.Length + c.InputLength <= 4096) &&
            sim.Calls.All(c => c.Settings == new SpiDebugSettings(Clock: profile.ReadProfile.ClockIndex)),
            "each page has WREN, one main-only full load at column zero, execute, BUSY/WEL check and ordered readback");
        Check(!sim.Calls.Any(c => c.Output[0] is 0x84 or 0x1F or 0xA1), "no random-load, feature write, protection change or LUT write is emitted");
        using var expected = new MemoryStream(data, writable: false);
        SpiNandReadResult verified = await SpiNandProgrammer.VerifyMainAsync(profile.ReadProfile, 0, data.Length, expected, 0, sim);
        Check(verified.BytesWritten == data.Length, "explicit verify reads and compares all main bytes");
        await ExpectAsync<SpiNandReadException>(() => SpiNandProgrammer.BlankCheckMainAsync(profile.ReadProfile, 0, 1, sim));

        var erase = SpiNandOperationPlan.CreateErase(profile, map, Binding, Target, 0, profile.BlockBytes, true);
        SpiNandOperationResult erased = await SpiNandProgrammer.EraseAsync(erase, Binding, Target, sim);
        Check(erased == new SpiNandOperationResult(profile.BlockBytes, 1, 0),
            "an original map remains usable after legitimate main[0] programming; unwritten spare markers are rechecked");
        SpiNandReadResult blank = await SpiNandProgrammer.BlankCheckMainAsync(profile.ReadProfile, 0, profile.BlockBytes, sim);
        Check(blank.BytesWritten == profile.BlockBytes, "explicit blank check succeeds after every main page was erased and checked");

        int calls = sim.Calls.Count;
        await ExpectAsync<InvalidOperationException>(() => SpiNandProgrammer.EraseAsync(erase, Binding, Target, sim));
        Check(sim.Calls.Count == calls, "operation plans are single-use, including successful plans");
        var badDigest = SpiNandOperationPlan.CreateProgram(profile, map, Binding, Target, 0, profile.BlockBytes, new string('0', 64), true);
        using var wrong = new MemoryStream(data, writable: false);
        await ExpectAsync<InvalidDataException>(() => SpiNandProgrammer.ProgramAsync(badDigest, wrong, 0, Binding, Target, sim));
        Check(sim.Calls.Count == calls, "a changed or unconfirmed image fails its digest before any hardware access");
    }

    private static async Task CheckPreflightGatesAsync(SpiNandProgramProfile profile)
    {
        foreach (Action<Simulation> fault in new Action<Simulation>[]
        {
            sim => sim.Id = [0xEF, 0xAA, 0x22], sim => sim.Configuration = 0x10,
            sim => sim.Protection = 0x7C, sim => sim.Lut[0] = 0x80,
            sim => sim.Lut[3] = 1, sim => sim.SpareMarkers[0] = [0, 0xFF],
            sim => sim.EccByPage[0] = 0x10, sim => sim.SuppressWel = true,
            sim => sim.ShortResponseOpcode = 0xA5, sim => sim.CanDebugSpi = false
        })
        {
            var sim = new Simulation();
            SpiNandBadBlockMap map = await CaptureAsync(profile, sim);
            sim.Calls.Clear();
            fault(sim);
            var plan = SpiNandOperationPlan.CreateErase(profile, map, Binding, Target, 0, profile.BlockBytes, true);
            SpiNandProgrammingException error = await ExpectAsync<SpiNandProgrammingException>(() =>
                SpiNandProgrammer.EraseAsync(plan, Binding, Target, sim));
            Check(error.State.PossiblyChangedBytes == 0 && error.State.VerifiedBytes == 0 &&
                !sim.Calls.Any(c => c.Output[0] is 0xD8 or 0x10), "failed identity, mode, protection, LUT, marker, ECC, WEL and response gates never issue destructive commands");
        }
        var mismatch = new Simulation();
        SpiNandBadBlockMap bound = await CaptureAsync(profile, mismatch);
        var boundPlan = SpiNandOperationPlan.CreateErase(profile, bound, Binding, Target, 0, profile.BlockBytes, true);
        mismatch.Calls.Clear();
        await ExpectAsync<InvalidOperationException>(() => SpiNandProgrammer.EraseAsync(boundPlan, "swapped-adapter", Target, mismatch));
        Check(mismatch.Calls.Count == 0, "the current execution binding is checked before SPI access");
    }

    private static async Task CheckFailureRangesAndNoRetriesAsync(SpiNandProgramProfile profile, string path)
    {
        byte[] data = Enumerable.Repeat((byte)0x42, (int)profile.BlockBytes).ToArray();
        foreach (string fault in new[] { "erase-fail", "program-fail", "readback", "blank", "transport" })
        {
            var sim = new Simulation();
            SpiNandBadBlockMap map = await CaptureAsync(profile, sim);
            sim.Fault = fault;
            sim.Calls.Clear();
            var plan = SpiNandOperationPlan.CreateProgram(profile, map, Binding, Target, 0, profile.BlockBytes, Digest(data), true);
            using var image = new MemoryStream(data, writable: false);
            SpiNandProgrammingException error = await ExpectAsync<SpiNandProgrammingException>(() =>
                SpiNandProgrammer.ProgramAsync(plan, image, 0, Binding, Target, sim));
            Check(error.State.PossiblyChangedBytes == profile.BlockBytes &&
                error.State.VerifiedBytes == (fault == "readback" ? 4096 : 0) &&
                sim.ProgrammedPages.Count == sim.ProgrammedPages.Distinct().Count(),
                "status, transport, blank and readback failures preserve the exact possible block range and verified prefix without retrying pages");
            int calls = sim.Calls.Count;
            await ExpectAsync<InvalidOperationException>(() => SpiNandProgrammer.ProgramAsync(plan, image, 0, Binding, Target, sim));
            Check(sim.Calls.Count == calls, "a failed plan cannot repeat its destructive operation");
        }
        SpiNandProgramProfile fastTimeout = Profile(Load(path, root => Nand(root)["geometry"]!["eraseTypes"]![0]!["timeoutMs"] = 2));
        var busy = new Simulation();
        SpiNandBadBlockMap busyMap = await CaptureAsync(fastTimeout, busy);
        busy.Fault = "busy";
        SpiNandProgrammingException timeout = await ExpectAsync<SpiNandProgrammingException>(() =>
            SpiNandProgrammer.EraseAsync(SpiNandOperationPlan.CreateErase(fastTimeout, busyMap, Binding, Target, 0, fastTimeout.BlockBytes, true), Binding, Target, busy));
        Check(timeout.InnerException is TimeoutException && timeout.State.PossiblyChangedBytes == fastTimeout.BlockBytes,
            "BUSY timeout records the block that might already have been erased");

        var cancelSim = new Simulation();
        SpiNandBadBlockMap cancelMap = await CaptureAsync(profile, cancelSim);
        using var cancellation = new CancellationTokenSource();
        cancelSim.OnProgram = page => { if (page == 1) cancellation.Cancel(); };
        using var cancelImage = new MemoryStream(data, writable: false);
        SpiNandProgrammingCanceledException cancelled = await ExpectAsync<SpiNandProgrammingCanceledException>(() =>
            SpiNandProgrammer.ProgramAsync(SpiNandOperationPlan.CreateProgram(profile, cancelMap, Binding, Target, 0, profile.BlockBytes, Digest(data), true),
                cancelImage, 0, Binding, Target, cancelSim, token: cancellation.Token));
        Check(cancelled.State.PossiblyChangedBytes == profile.BlockBytes && cancelled.State.VerifiedBytes == 2048 &&
            cancelled.CancellationToken == cancellation.Token && cancelSim.ProgrammedPages.SequenceEqual(new[] { 0, 1 }),
            "cancellation after a sent page reports a possibly modified block and only the readback-verified prefix");
    }

    private static Task<SpiNandBadBlockMap> CaptureAsync(SpiNandProgramProfile profile, Simulation sim)
        => SpiNandProgrammer.CaptureBadBlockMapAsync(profile, Binding, Target, true, sim);
    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static int Row(byte[] output) => output[1] << 16 | output[2] << 8 | output[3];
    private static JsonNode Nand(JsonObject root) => root["chips"]!.AsArray().Single(chip => chip!["bus"]!.GetValue<string>() == "SPI_NAND")!;
    private static SpiNandProgramProfile Profile(ChipCatalog catalog)
        => SpiNandProgramProfile.FromCatalog(catalog, catalog.Chips.Single(chip => chip.Bus == "SPI_NAND"));
    private static ChipCatalog Load(string path, Action<JsonObject>? mutate = null)
    {
        JsonObject root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "chips.json")))!.AsObject();
        mutate?.Invoke(root);
        File.WriteAllText(path, root.ToJsonString());
        return ChipCatalog.Load(path);
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("SPI NAND programming check failed: " + message);
    }
    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private sealed class ProgressRecorder : IProgress<long>
    {
        public List<long> Values { get; } = [];
        public void Report(long value) => Values.Add(value);
    }
    private sealed record Call(SpiTransferKind Kind, byte[] Output, int InputLength, SpiDebugSettings? Settings);

    private sealed class Simulation : IProgrammerSpiDebugger
    {
        private readonly Dictionary<int, byte[]> pages = [];
        private byte[] cache = Enumerable.Repeat((byte)0xFF, 2112).ToArray();
        private int loadedPage, busyRemaining;
        private byte status;
        private bool erased;
        public bool CanDebugSpi { get; set; } = true;
        public List<Call> Calls { get; } = [];
        public List<int> ProgrammedPages { get; } = [];
        public List<int> ErasedBlocks { get; } = [];
        public Dictionary<int, byte> MainMarkers { get; } = [];
        public Dictionary<int, byte[]> SpareMarkers { get; } = [];
        public Dictionary<int, byte> EccByPage { get; } = [];
        public byte[] Id { get; set; } = [0xEF, 0xAA, 0x21];
        public byte[] Lut { get; } = new byte[80];
        public byte Configuration { get; set; } = 0x18;
        public byte Protection { get; set; }
        public bool SuppressWel { get; set; }
        public byte? ShortResponseOpcode { get; set; }
        public int BusyReadsPerOperation { get; init; }
        public string? Fault { get; set; }
        public Action? OnFirstId { get; set; }
        public Action<int>? OnProgram { get; set; }
        public Action? OnFeatureWrite { get; set; }

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(new Call(kind, output.ToArray(), inputLength, settings));
            byte[] response = [];
            byte opcode = output[0];
            Check(kind == (inputLength == 0 ? SpiTransferKind.Write : SpiTransferKind.CommandRead), "correct CS transaction kind");
            Check(output.Length + inputLength <= 4096, "bounded SPI transaction");
            switch (opcode)
            {
                case 0x9F:
                    Check(output.SequenceEqual(new byte[] { 0x9F, 0 }) && inputLength == 3, "exact fresh NAND ID frame");
                    OnFirstId?.Invoke(); OnFirstId = null;
                    response = Id;
                    break;
                case 0x0F:
                    Check(output.Length == 2 && inputLength == 1, "feature-read frame");
                    byte value = output[1] switch
                    {
                        0xA0 => Protection, 0xB0 => Configuration,
                        0xC0 => (byte)(status | (busyRemaining-- > 0 || Fault == "busy" && erased ? 1 : 0)),
                        _ => throw new InvalidOperationException("Unsupported feature")
                    };
                    response = [value];
                    break;
                case 0xA5:
                    Check(output.SequenceEqual(new byte[] { 0xA5, 0 }) && inputLength == 80, "20 BE16 LBA/PBA links after one dummy");
                    response = Lut.ToArray();
                    break;
                case 0x13:
                    Check(output.Length == 4, "page-load row frame");
                    loadedPage = Row(output);
                    cache = Page(loadedPage);
                    status = EccByPage.GetValueOrDefault(loadedPage);
                    busyRemaining = BusyReadsPerOperation;
                    break;
                case 0x03:
                    Check(output.Length == 4 && output[3] == 0, "cache-read column and dummy");
                    int column = output[1] << 8 | output[2];
                    response = cache.AsSpan(column, inputLength).ToArray();
                    if (Fault == "readback" && ProgrammedPages.Contains(loadedPage) && loadedPage == 2) response[0] ^= 1;
                    break;
                case 0x06: status = SuppressWel ? (byte)0 : (byte)2; break;
                case 0x1F:
                    Check(output.Length == 3 && inputLength == 0 && output[1] is 0xA0 or 0xB0, "exact volatile NAND feature write");
                    if (Fault != "ignore-feature" && !(Fault == "restore-feature" && output[1] == 0xB0 && output[2] == 0x18))
                    {
                        if (output[1] == 0xA0) Protection = output[2]; else Configuration = output[2];
                    }
                    OnFeatureWrite?.Invoke(); OnFeatureWrite = null;
                    break;
                case 0x04: status &= 0xFD; break;
                case 0xD8:
                    Check((status & 3) == 2 && (Protection & 0xFB) == 0 && output.Length == 4 && Row(output) % 64 == 0, "unprotected, write-enabled aligned block erase");
                    int block = Row(output) / 64;
                    ErasedBlocks.Add(block);
                    for (int page = block * 64; page < block * 64 + 64; page++) pages.Remove(page);
                    erased = true;
                    status = Fault == "erase-fail" ? (byte)4 : (byte)0;
                    busyRemaining = BusyReadsPerOperation;
                    if (Fault == "blank") { byte[] dirty = Page(block * 64); dirty[10] = 0; pages[block * 64] = dirty; }
                    if (Fault == "transport") throw new IOException("Erase command sent but transport completion unknown");
                    break;
                case 0x02:
                    Check((status & 3) == 2 && output.Length == 2051 && output[1] == 0 && output[2] == 0, "exact once-only complete main page with WEL and no OOB");
                    cache = Enumerable.Repeat((byte)0xFF, 2112).ToArray();
                    output.AsSpan(3).CopyTo(cache);
                    break;
                case 0x10:
                    int destination = Row(output);
                    Check((status & 3) == 2 && output.Length == 4 && ErasedBlocks.Contains(destination / 64) &&
                        !ProgrammedPages.Contains(destination) && (destination % 64 == 0 || ProgrammedPages.Last() == destination - 1),
                        "program only erased pages once in ascending page order");
                    pages[destination] = cache.ToArray();
                    ProgrammedPages.Add(destination);
                    status = Fault == "program-fail" ? (byte)8 : (byte)0;
                    busyRemaining = BusyReadsPerOperation;
                    OnProgram?.Invoke(destination);
                    break;
                default: throw new InvalidOperationException($"Unexpected NAND opcode {opcode:X2}");
            }
            if (opcode == ShortResponseOpcode && response.Length > 0) response = response[..^1];
            return Task.FromResult(response);
        }

        public byte[] MainBytes(int address, int length)
        {
            byte[] result = new byte[length];
            int completed = 0;
            while (completed < length)
            {
                int current = address + completed, column = current % 2048;
                int count = Math.Min(2048 - column, length - completed);
                Page(current / 2048).AsSpan(column, count).CopyTo(result.AsSpan(completed));
                completed += count;
            }
            return result;
        }

        private byte[] Page(int page)
        {
            if (pages.TryGetValue(page, out byte[]? data)) return data.ToArray();
            var result = Enumerable.Repeat((byte)0xFF, 2112).ToArray();
            if (page % 64 == 0)
            {
                result[0] = MainMarkers.GetValueOrDefault(page / 64, (byte)0xFF);
                if (SpareMarkers.TryGetValue(page / 64, out byte[]? markers)) markers.CopyTo(result, 2048);
            }
            return result;
        }
    }
}
