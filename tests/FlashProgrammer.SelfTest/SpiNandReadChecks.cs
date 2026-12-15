using System.Text.Json.Nodes;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class SpiNandTestChip
{
    private const string Key = "winbond-w25n01gvzeig";

    public static ChipEntry Get(ChipCatalog catalog) => catalog.Chips.Single(chip => chip.Key == Key);
    public static JsonNode Get(JsonObject root)
        => root["chips"]!.AsArray().Single(chip => chip!["key"]!.GetValue<string>() == Key)!;
}

internal static class SpiNandReadChecks
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "spi-nand-read-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "chips.json");
            ChipCatalog catalog = Load(path);
            ChipEntry chip = SpiNandTestChip.Get(catalog);
            SpiNandReadProfile profile = SpiNandReadProfile.FromCatalog(catalog, chip);
            Check(profile.CapacityBytes == 128L << 20 && profile.PageBytes == 2048 && profile.ClockIndex == 6 &&
                profile.ActualClockHz == 937500 && profile.Protocol.PageReadTimeoutMs == 100,
                "read profile copies validated geometry, timing and a clock below the selected limit");
            Expect<ArgumentException>(() => SpiNandReadProfile.FromCatalog(Load(path), chip));
            Expect<NotSupportedException>(() => SpiNandReadProfile.FromCatalog(catalog, catalog.Chips.First()));
            CheckProfileRestrictions(path);
            await CheckFramingAndPagesAsync(profile);
            await CheckIdentityAndFeaturesAsync(profile);
            await CheckBoundsAsync(profile);
            await CheckEccAndFailuresAsync(profile, path);
            await CheckStreamingAndCancellationAsync(profile);
            Console.WriteLine("PASS: SPI NAND read-only exact ID/profile gates, page framing, ECC, BUSY, bounds, streaming and cancellation");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void CheckProfileRestrictions(string path)
    {
        foreach (Action<JsonObject> mutate in new Action<JsonObject>[]
        {
            root => { SpiNandTestChip.Get(root)["idMatch"]![0]!["mask"] = "FFFF00"; SpiNandTestChip.Get(root)["idMatch"]![0]!["value"] = "EFAA00"; },
            root => SpiNandTestChip.Get(root)["idMatch"]![0]!["value"] = "EFAA22",
            root => Parameters(root)["rowAddressBytes"] = 2,
            root => Parameters(root)["readCacheOpcode"] = "0B",
        })
        {
            ChipCatalog changed = Load(path, mutate);
            Expect<NotSupportedException>(() => SpiNandReadProfile.FromCatalog(changed,
                SpiNandTestChip.Get(changed)));
        }
        ChipCatalog noDummy = Load(path, root =>
        {
            JsonNode readId = root["protocolProfiles"]!["nand-111-buffer"]!["readId"]!;
            readId["method"] = "spi-opcode";
            readId["dummyBytes"] = 0;
        });
        Expect<NotSupportedException>(() => SpiNandReadProfile.FromCatalog(noDummy,
            SpiNandTestChip.Get(noDummy)));
        ChipCatalog wrongGeometry = Load(path, root =>
        {
            SpiNandTestChip.Get(root)["geometry"]!["capacityBytes"] = 64L << 20;
            SpiNandTestChip.Get(root)["geometry"]!["blocksPerDie"] = 512;
        });
        Expect<NotSupportedException>(() => SpiNandReadProfile.FromCatalog(wrongGeometry,
            SpiNandTestChip.Get(wrongGeometry)));
        ChipCatalog snapshot = Load(path);
        File.Delete(path);
        _ = SpiNandReadProfile.FromCatalog(snapshot, SpiNandTestChip.Get(snapshot));
    }

    private static async Task CheckFramingAndPagesAsync(SpiNandReadProfile profile)
    {
        var sim = new Simulation { BusyReadsAfterPage = 2 };
        sim.PageStatuses[1] = 0x10;
        using var destination = new MemoryStream();
        var progress = new ProgressRecorder();
        SpiNandReadResult result = await SpiNandReader.ReadMainAsync(profile, 2046, 2052, destination, sim, progress);
        Check(result == new SpiNandReadResult(2052, 3, 1), "reads report streamed bytes, pages and corrected-page count");
        Check(destination.ToArray().SequenceEqual(Expected(2046, 2052)), "unaligned reads preserve data across NAND pages");
        Check(progress.Values.SequenceEqual(new long[] { 2, 2050, 2052 }), "progress reports only completed page slices");
        byte[][] loads = sim.Calls.Where(call => call.Output[0] == 0x13).Select(call => call.Output).ToArray();
        Check(loads.Length == 3 && loads[0].SequenceEqual(new byte[] { 0x13, 0, 0, 0 }) &&
            loads[1].SequenceEqual(new byte[] { 0x13, 0, 0, 1 }) &&
            loads[2].SequenceEqual(new byte[] { 0x13, 0, 0, 2 }), "page loads use big-endian row addresses");
        var cache = sim.Calls.Where(call => call.Output[0] == 0x03).ToArray();
        Check(cache[0].Output.SequenceEqual(new byte[] { 0x03, 0x07, 0xFE, 0 }) && cache[0].InputLength == 2 &&
            cache[1].Output.SequenceEqual(new byte[] { 0x03, 0, 0, 0 }) && cache[1].InputLength == 2048 &&
            cache[2].InputLength == 2, "cache reads retain column, one dummy byte, and page-local lengths");
        Check(sim.Calls[0].Output.SequenceEqual(new byte[] { 0x9F, 0 }) && sim.Calls[0].InputLength == 3 &&
            sim.Calls.All(call => call.Output.Length + call.InputLength <= 4096) &&
            sim.Calls.All(call => call.Settings == new SpiDebugSettings(Clock: 6)),
            "fresh ID and all CS transactions stay within the SPI limit at mode 0/MSB-first/CS0");
        Check(sim.Calls.All(call => call.Kind == (call.Output[0] == 0x13 ? SpiTransferKind.Write : SpiTransferKind.CommandRead)),
            "each page-load, feature and cache read uses a separate complete CS transaction");
        Check(sim.BusyStatusReads == 6, "BUSY is polled after every page load");
        using var tail = new MemoryStream();
        var last = new Simulation();
        await SpiNandReader.ReadMainAsync(profile, profile.CapacityBytes - 2, 2, tail, last);
        Check(last.Calls.Single(call => call.Output[0] == 0x13).Output.SequenceEqual(new byte[] { 0x13, 0, 0xFF, 0xFF }) &&
            tail.ToArray().SequenceEqual(Expected(profile.CapacityBytes - 2, 2)), "the final page and final bytes do not wrap");
    }

    private static async Task CheckIdentityAndFeaturesAsync(SpiNandReadProfile profile)
    {
        foreach (byte[] id in new byte[][] { [0xEF, 0xAA, 0x22], [0xEF, 0xAA], [0, 0, 0], [0xFF, 0xFF, 0xFF] })
        {
            var sim = new Simulation { Id = id };
            using var output = new MemoryStream();
            SpiNandReadException error = await ExpectAsync<SpiNandReadException>(() =>
                SpiNandReader.ReadMainAsync(profile, 0, 1, output, sim));
            Check(error.BytesWritten == 0 && output.Length == 0 && sim.Calls.Count == 1,
                "wrong, floating and short IDs fail before any page, status or feature command");
        }
        foreach (byte features in new byte[] { 0x00, 0x08, 0x10, 0x58, 0x98, 0xFF })
        {
            var sim = new Simulation { Features = features };
            using var output = new MemoryStream();
            await ExpectAsync<SpiNandReadException>(() => SpiNandReader.ReadMainAsync(profile, 0, 1, output, sim));
            Check(output.Length == 0 && !sim.Calls.Any(call => call.Output[0] == 0x13),
                "disabled ECC/buffer and other B0 modes are rejected without changing features");
        }
        var changedIdentity = new Simulation();
        using var destination = new MemoryStream();
        await SpiNandReader.ReadMainAsync(profile, 0, 1, destination, changedIdentity);
        changedIdentity.Id = [0xEF, 0xAA, 0x22];
        int priorCalls = changedIdentity.Calls.Count;
        await ExpectAsync<SpiNandReadException>(() => SpiNandReader.ReadMainAsync(profile, 1, 1, destination, changedIdentity));
        Check(changedIdentity.Calls.Count == priorCalls + 1 && destination.Length == 1, "identity is checked on each read operation");
    }

    private static async Task CheckBoundsAsync(SpiNandReadProfile profile)
    {
        var sim = new Simulation();
        using var output = new MemoryStream();
        foreach ((long address, long length) in new[] { (-1L, 1L), (0L, 0L), (profile.CapacityBytes, 1L),
            (profile.CapacityBytes - 1, 2L), (1L, long.MaxValue) })
            await ExpectAsync<ArgumentOutOfRangeException>(() => SpiNandReader.ReadMainAsync(profile, address, length, output, sim));
        using var readOnly = new MemoryStream([0x00], writable: false);
        await ExpectAsync<ArgumentException>(() => SpiNandReader.ReadMainAsync(profile, 0, 1, readOnly, sim));
        sim.CanDebugSpi = false;
        await ExpectAsync<InvalidOperationException>(() => SpiNandReader.ReadMainAsync(profile, 0, 1, output, sim));
        Check(sim.Calls.Count == 0, "stream, capacity and capability bounds reject before SPI access");
    }

    private static async Task CheckEccAndFailuresAsync(SpiNandReadProfile profile, string path)
    {
        foreach (byte status in new byte[] { 0x20, 0x30 })
        {
            var sim = new Simulation();
            sim.PageStatuses[1] = status;
            using var output = new MemoryStream();
            SpiNandReadException error = await ExpectAsync<SpiNandReadException>(() =>
                SpiNandReader.ReadMainAsync(profile, 0, 4096, output, sim));
            Check(error.BytesWritten == 2048 && error.FailingPage == 1 && error.Status == status && output.Length == 2048 &&
                sim.Calls.Count(call => call.Output[0] == 0x03) == 1,
                "uncorrectable and unsupported ECC retain raw status and never output the failing page");
        }
        foreach (byte opcode in new byte[] { 0x0F, 0x03, 0x13 })
        {
            var sim = new Simulation { WrongLengthOpcode = opcode };
            using var output = new MemoryStream();
            await ExpectAsync<SpiNandReadException>(() => SpiNandReader.ReadMainAsync(profile, 0, 1, output, sim));
            Check(output.Length == 0, "short or unexpected transfer responses are never treated as valid data");
        }
        var nativeFailure = new Simulation { FailCachePage = 1 };
        using var partial = new MemoryStream();
        SpiNandReadException io = await ExpectAsync<SpiNandReadException>(() =>
            SpiNandReader.ReadMainAsync(profile, 0, 4096, partial, nativeFailure));
        Check(io.BytesWritten == 2048 && io.FailingPage == 1 && partial.Length == 2048, "transfer failure retains the completed prefix");
        ChipCatalog quick = Load(path, root => SpiNandTestChip.Get(root)["timeoutsMs"]!["pageRead"] = 2);
        SpiNandReadProfile quickProfile = SpiNandReadProfile.FromCatalog(quick, SpiNandTestChip.Get(quick));
        var busy = new Simulation { StuckBusyAfterPage = true };
        using var blank = new MemoryStream();
        SpiNandReadException timeout = await ExpectAsync<SpiNandReadException>(() =>
            SpiNandReader.ReadMainAsync(quickProfile, 0, 1, blank, busy));
        Check(timeout.InnerException is TimeoutException && blank.Length == 0 && busy.Calls.Count(call => call.Output[0] == 0x13) == 1,
            "BUSY times out without retrying page loads or outputting data");
    }

    private static async Task CheckStreamingAndCancellationAsync(SpiNandReadProfile profile)
    {
        using var sink = new CountingSink();
        const int length = 1024 * 1024;
        SpiNandReadResult result = await SpiNandReader.ReadMainAsync(profile, 0, length, sink, new Simulation());
        Check(result.BytesWritten == length && sink.Count == length && sink.LargestWrite == 2048,
            "non-seekable streaming output keeps each write bounded to one page");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var sim = new Simulation();
        await ExpectAsync<OperationCanceledException>(() => SpiNandReader.ReadMainAsync(profile, 0, 1, sink, sim, token: cancellation.Token));
        Check(sim.Calls.Count == 0, "pre-cancellation makes no bus call");
        using var midRead = new CancellationTokenSource();
        using var partial = new MemoryStream();
        var progress = new ProgressRecorder { OnReport = _ => midRead.Cancel() };
        var midSim = new Simulation();
        await ExpectAsync<OperationCanceledException>(() =>
            SpiNandReader.ReadMainAsync(profile, 0, 4096, partial, midSim, progress, midRead.Token));
        Check(partial.Length == 2048 && midSim.Calls.Count(call => call.Output[0] == 0x13) == 1,
            "cancellation stops after the last accepted page slice");
    }

    private static ChipCatalog Load(string path, Action<JsonObject>? mutate = null)
    {
        JsonObject root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "chips.json")))!.AsObject();
        mutate?.Invoke(root);
        File.WriteAllText(path, root.ToJsonString());
        return ChipCatalog.Load(path);
    }

    private static JsonNode Parameters(JsonObject root) => root["protocolProfiles"]!["nand-111-buffer"]!["parameters"]!;
    private static byte[] Expected(long address, int count) => Enumerable.Range(0, count).Select(i => DataByte(address + i)).ToArray();
    private static byte DataByte(long address) => (byte)((address / 2048 * 7 + address % 2048) & 255);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("SPI NAND read check failed: " + message);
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

    private sealed class ProgressRecorder : IProgress<long>
    {
        public List<long> Values { get; } = [];
        public Action<long>? OnReport { get; init; }
        public void Report(long value) { Values.Add(value); OnReport?.Invoke(value); }
    }

    private sealed class CountingSink : Stream
    {
        public long Count { get; private set; }
        public int LargestWrite { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Add(count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Add(buffer.Length);
            return ValueTask.CompletedTask;
        }
        private void Add(int count) { Count += count; LargestWrite = Math.Max(LargestWrite, count); }
    }

    private sealed class Simulation : IProgrammerSpiDebugger
    {
        private long page;
        private int busyRemaining;
        private bool pageLoaded;
        public bool CanDebugSpi { get; set; } = true;
        public byte[] Id { get; set; } = [0xEF, 0xAA, 0x21];
        public byte Features { get; set; } = 0x18;
        public byte? WrongLengthOpcode { get; set; }
        public int BusyReadsAfterPage { get; set; }
        public bool StuckBusyAfterPage { get; set; }
        public long? FailCachePage { get; set; }
        public int BusyStatusReads { get; private set; }
        public Dictionary<long, byte> PageStatuses { get; } = [];
        public List<(SpiTransferKind Kind, byte[] Output, int InputLength, SpiDebugSettings? Settings)> Calls { get; } = [];

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add((kind, output.ToArray(), inputLength, settings));
            if (WrongLengthOpcode == output[0]) return Task.FromResult(new byte[inputLength + 1]);
            switch (output[0])
            {
                case 0x9F:
                    Check(kind == SpiTransferKind.CommandRead && output.SequenceEqual(new byte[] { 0x9F, 0 }) && inputLength == 3,
                        "simulation expects one dummy byte in ID transaction");
                    return Task.FromResult(Id.ToArray());
                case 0x0F:
                    Check(kind == SpiTransferKind.CommandRead && output.Length == 2 && inputLength == 1,
                        "simulation expects GET FEATURE opcode and one register");
                    if (output[1] == 0xB0) return Task.FromResult(new byte[] { Features });
                    Check(output[1] == 0xC0, "reader accesses only B0 and C0 feature registers");
                    if (pageLoaded && (StuckBusyAfterPage || busyRemaining-- > 0))
                    {
                        BusyStatusReads++;
                        return Task.FromResult(new byte[] { 1 });
                    }
                    return Task.FromResult(new byte[] { PageStatuses.GetValueOrDefault(page) });
                case 0x13:
                    Check(kind == SpiTransferKind.Write && output.Length == 4 && inputLength == 0, "simulation expects three row-address bytes");
                    page = ((long)output[1] << 16) | ((long)output[2] << 8) | output[3];
                    pageLoaded = true;
                    busyRemaining = BusyReadsAfterPage;
                    return Task.FromResult(Array.Empty<byte>());
                case 0x03:
                    Check(kind == SpiTransferKind.CommandRead && output.Length == 4 && output[3] == 0,
                        "simulation expects two column bytes and one cache-read dummy byte");
                    int column = (output[1] << 8) | output[2];
                    Check(pageLoaded && column + inputLength <= 2048, "cache reads cannot reach OOB or another page");
                    if (page == FailCachePage) throw new IOException("simulated SPI transfer failure");
                    return Task.FromResult(Expected(page * 2048 + column, inputLength));
                default:
                    throw new InvalidOperationException($"Read-only service issued unexpected opcode 0x{output[0]:X2}.");
            }
        }
    }
}
