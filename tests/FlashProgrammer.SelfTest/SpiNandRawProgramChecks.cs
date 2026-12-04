using System.Security.Cryptography;
using FlashProgrammer.Chips;
using FlashProgrammer.Core.Programmers;

namespace FlashProgrammer.SelfTest;

internal static class SpiNandRawProgramChecks
{
    private const string Binding = "offline-adapter:raw";
    private const string Target = "offline-target:raw";

    public static async Task RunAsync()
    {
        ChipCatalog catalog = ChipCatalog.Load(Path.Combine(AppContext.BaseDirectory, "chips.json"));
        ChipEntry chip = catalog.Chips.Single(item => item.Bus == "SPI_NAND");
        SpiNandProgramProfile profile = SpiNandProgramProfile.FromCatalog(catalog, chip);

        var sim = new RawNandFake();
        SpiNandBadBlockMap map = await CaptureAsync(profile, sim);
        sim.Configuration = 0x98;
        byte[] image = MakeImage(profile);
        var plan = SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 64, Digest(image), true);
        Check(plan.RawPageBytes == 2112 && plan.ImageByteLength == 64L * 2112 &&
            plan.DevicePageTargets is [{ DeviceBlock: 0, FirstDevicePage: 0, PageCount: 64 }],
            "raw plan exposes device-page targets and exact interleaved main+OOB size");
        Expect<ArgumentOutOfRangeException>(() => SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 1, 64, Digest(image), true));
        Expect<ArgumentOutOfRangeException>(() => SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 63, Digest(image), true));
        Expect<InvalidOperationException>(() => SpiNandRawProgramPlan.Create(profile, map, "other", Target, 0, 64, Digest(image), true));
        Expect<InvalidOperationException>(() => SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 64, Digest(image), false));

        sim.ClearCalls();
        using (var source = new MemoryStream(image, writable: false))
        {
            SpiNandRawProgramResult result = await SpiNandRawProgrammer.ProgramAsync(plan, source, 0, Binding, Target, sim);
            Check(result == new SpiNandRawProgramResult(image.Length, 1, 64), "raw write reports the fully read-back range");
        }
        Check(sim.Configuration == 0x98 && sim.ConfigurationWrites.SequenceEqual(new byte[] { 0x88, 0x98 }),
            "ECC is disabled with BUF enabled while preserving unrelated B0 bits, then the original B0 is restored");
        Check(sim.Pages[0].AsSpan().SequenceEqual(image.AsSpan(0, 2112)) && sim.Pages[63].AsSpan().SequenceEqual(image.AsSpan(63 * 2112, 2112)),
            "raw programming preserves and verifies every OOB byte, including OOB[1]");
        Check(sim.Calls.Count(call => call.Output[0] == 0xD8) == 1 && sim.Calls.Count(call => call.Output[0] == 0x10) == 64 &&
            sim.Calls.All(call => call.Output.Length + call.InputLength <= 4096),
            "one physical block is erased once and every page is fully programmed in bounded transactions");

        var badSourceSim = new RawNandFake();
        map = await CaptureAsync(profile, badSourceSim);
        byte[] badSource = MakeImage(profile); badSource[2048] = 0;
        var badSourcePlan = SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 64, Digest(badSource), true);
        badSourceSim.ClearCalls();
        using (var source = new MemoryStream(badSource, writable: false))
            await ExpectAsync<InvalidDataException>(() => SpiNandRawProgrammer.ProgramAsync(badSourcePlan, source, 0, Binding, Target, badSourceSim));
        Check(badSourceSim.Calls.Count == 0, "source factory marker bytes are rejected before any hardware access");

        var badMainMarkerImage = MakeImage(profile); badMainMarkerImage[0] = 0;
        var badMainMarkerPlan = SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 64, Digest(badMainMarkerImage), true);
        using (var source = new MemoryStream(badMainMarkerImage, writable: false))
            await ExpectAsync<InvalidDataException>(() => SpiNandRawProgrammer.ProgramAsync(badMainMarkerPlan, source, 0, Binding, Target, badSourceSim));
        Check(badSourceSim.Calls.Count == 0, "raw source main[0] factory marker must remain erased");

        var targetBadSim = new RawNandFake();
        map = await CaptureAsync(profile, targetBadSim);
        byte[] targetMarkerPage = Enumerable.Repeat((byte)0xFF, 2112).ToArray();
        targetMarkerPage[2048] = 0;
        targetBadSim.Pages[0] = targetMarkerPage;
        targetBadSim.ClearCalls();
        var targetBadPlan = SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 64, Digest(image), true);
        using (var source = new MemoryStream(image, writable: false))
        {
            SpiNandRawProgrammingException error = await ExpectAsync<SpiNandRawProgrammingException>(() =>
                SpiNandRawProgrammer.ProgramAsync(targetBadPlan, source, 0, Binding, Target, targetBadSim));
            Check(error.State.PossiblyChangedPages == 0, "a newly detected target marker has no destructive range");
        }
        Check(!targetBadSim.Calls.Any(call => call.Output[0] is 0xD8 or 0x10) && targetBadSim.Configuration == 0x18,
            "target marker change blocks erase and temporary configuration is restored");

        var main0TargetSim = new RawNandFake();
        map = await CaptureAsync(profile, main0TargetSim);
        byte[] main0MarkerPage = Enumerable.Repeat((byte)0xFF, 2112).ToArray();
        main0MarkerPage[0] = 0;
        main0TargetSim.Pages[0] = main0MarkerPage;
        var main0TargetPlan = SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 64, Digest(image), true);
        main0TargetSim.ClearCalls();
        using (var source = new MemoryStream(image, writable: false))
        {
            SpiNandRawProgrammingException error = await ExpectAsync<SpiNandRawProgrammingException>(() =>
                SpiNandRawProgrammer.ProgramAsync(main0TargetPlan, source, 0, Binding, Target, main0TargetSim));
            Check(error.State.PossiblyChangedPages == 0, "changed main[0] marker has no destructive range");
        }
        Check(!main0TargetSim.Calls.Any(call => call.Output[0] is 0xD8 or 0x10) && main0TargetSim.Configuration == 0x18,
            "raw writer rechecks main[0] before erase and restores B0 after refusal");

        var oob1TargetSim = new RawNandFake();
        byte[] preexistingPage = Enumerable.Repeat((byte)0xFF, 2112).ToArray();
        preexistingPage[2049] = 0x5A;
        oob1TargetSim.Pages[0] = preexistingPage;
        map = await CaptureAsync(profile, oob1TargetSim);
        Check(map.BadBlockCount == 0, "a non-FF OOB[1] value does not mark the block bad");
        var oob1TargetPlan = SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 64, Digest(image), true);
        using (var source = new MemoryStream(image, writable: false))
            await SpiNandRawProgrammer.ProgramAsync(oob1TargetPlan, source, 0, Binding, Target, oob1TargetSim);
        Check(oob1TargetSim.Pages[0][2049] == image[2049], "raw restore remains byte-exact for OOB[1] on an otherwise good block");

        var factoryBadSim = new RawNandFake { FactoryBadBlock = 0 };
        map = await CaptureAsync(profile, factoryBadSim);
        Expect<InvalidOperationException>(() => SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 64, Digest(image), true));

        var otpSim = new RawNandFake();
        map = await CaptureAsync(profile, otpSim);
        otpSim.Configuration = 0xD8;
        var otpPlan = SpiNandRawProgramPlan.Create(profile, map, Binding, Target, 0, 64, Digest(image), true);
        otpSim.ClearCalls();
        using (var source = new MemoryStream(image, writable: false))
            await ExpectAsync<SpiNandRawProgrammingException>(() => SpiNandRawProgrammer.ProgramAsync(otpPlan, source, 0, Binding, Target, otpSim));
        Check(otpSim.Configuration == 0xD8 && otpSim.ConfigurationWrites.Count == 0 && !otpSim.Calls.Any(call => call.Output[0] is 0xD8 or 0x10),
            "OTP-E enabled blocks raw-array restore without changing configuration or array contents");

        Console.WriteLine("PASS: SPI NAND raw main+OOB plan, dynamic ECC/BUF B0 restore, marker policy, fixed device-page range, erase/program/readback");
    }

    private static async Task<SpiNandBadBlockMap> CaptureAsync(SpiNandProgramProfile profile, RawNandFake sim)
        => await SpiNandProgrammer.CaptureBadBlockMapAsync(profile, Binding, Target, true, sim);

    private static byte[] MakeImage(SpiNandProgramProfile profile)
    {
        byte[] image = new byte[64 * (int)(profile.PageBytes + profile.Protocol.OobBytes)];
        for (int i = 0; i < image.Length; i++) image[i] = (byte)(i * 31 + i / 2112);
        image[0] = 0xFF;       // Main-area factory marker on the block's first page.
        image[2048] = 0xFF;    // OOB factory marker; OOB[1] remains caller data.
        image[2049] = 0x37;
        return image;
    }

    private static string Digest(byte[] image) => Convert.ToHexString(SHA256.HashData(image));
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("SPI NAND raw-program check failed: " + message);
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

    private sealed record Call(byte[] Output, int InputLength);

    private sealed class RawNandFake : IProgrammerSpiDebugger
    {
        private readonly byte[] cache = Enumerable.Repeat((byte)0xFF, 2112).ToArray();
        private int loadedPage;
        private byte status;
        private byte[] programBuffer = Enumerable.Repeat((byte)0xFF, 2112).ToArray();
        public bool CanDebugSpi => true;
        public byte Configuration { get; set; } = 0x18;
        public int FactoryBadBlock { get; init; } = -1;
        public Dictionary<int, byte[]> Pages { get; } = [];
        public List<byte> ConfigurationWrites { get; } = [];
        public List<Call> Calls { get; } = [];

        public Task<byte[]> ExecuteSpiTransferAsync(SpiTransferKind kind, byte[] output, int inputLength,
            SpiDebugSettings? settings = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(new Call(output.ToArray(), inputLength));
            Check(output.Length > 0 && output.Length + inputLength <= 4096, "valid bounded transaction");
            byte[] response = [];
            switch (output[0])
            {
                case 0x9F: response = [0xEF, 0xAA, 0x21]; break;
                case 0x0F:
                    response = [output[1] switch { 0xA0 => (byte)0, 0xB0 => Configuration, 0xC0 => status, _ => throw new InvalidOperationException("Unexpected feature register") }];
                    break;
                case 0xA5: response = new byte[80]; break;
                case 0x13:
                    loadedPage = Row(output);
                    Array.Copy(Page(loadedPage), cache, cache.Length);
                    break;
                case 0x03:
                    int column = output[1] << 8 | output[2];
                    response = cache.AsSpan(column, inputLength).ToArray();
                    break;
                case 0x1F:
                    Check(output[1] == 0xB0 && inputLength == 0, "B0 configuration write frame");
                    Configuration = output[2]; ConfigurationWrites.Add(Configuration);
                    break;
                case 0x06: status = 0x02; break;
                case 0x04: status = 0; break;
                case 0xD8:
                    Check((status & 2) != 0 && Row(output) % 64 == 0, "WREN before aligned block erase");
                    int first = Row(output);
                    for (int p = first; p < first + 64; p++) Pages.Remove(p);
                    status = 0;
                    break;
                case 0x02:
                    Check(output.Length == 2115 && (status & 2) != 0, "full raw main+OOB page load with WEL");
                    Array.Fill(programBuffer, (byte)0xFF);
                    output.AsSpan(3).CopyTo(programBuffer);
                    break;
                case 0x10:
                    Check((status & 2) != 0, "WEL before page execute");
                    Pages[Row(output)] = programBuffer.ToArray();
                    status = 0;
                    break;
                default: throw new InvalidOperationException($"Unexpected SPI opcode {output[0]:X2}");
            }
            return Task.FromResult(response);
        }

        public void ClearCalls() { Calls.Clear(); ConfigurationWrites.Clear(); }

        private byte[] Page(int page)
        {
            if (Pages.TryGetValue(page, out byte[]? data)) return data;
            byte[] blank = Enumerable.Repeat((byte)0xFF, 2112).ToArray();
            if (page == FactoryBadBlock * 64) blank[2048] = 0;
            return blank;
        }

        private static int Row(byte[] frame) => frame[1] << 16 | frame[2] << 8 | frame[3];
    }
}
