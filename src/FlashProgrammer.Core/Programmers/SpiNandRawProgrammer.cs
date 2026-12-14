using System.Diagnostics;
using System.Security.Cryptography;

namespace FlashProgrammer.Core.Programmers;

public sealed record SpiNandRawPageTarget(int DeviceBlock, int FirstDevicePage, int PageCount);
public sealed record SpiNandRawProgramResult(long VerifiedBytes, long ErasedBlocks, long ProgrammedPages);
public sealed record SpiNandRawModificationState(int FirstDevicePage, int PossiblyChangedPages,
    long VerifiedBytes, int OperationDevicePage);

public sealed class SpiNandRawProgrammingException(string message, SpiNandRawModificationState state,
    byte? status, Exception inner) : IOException(message, inner)
{
    public SpiNandRawModificationState State { get; } = state;
    public byte? Status { get; } = status;
}

public sealed class SpiNandRawProgrammingCanceledException(string message, SpiNandRawModificationState state,
    Exception inner, CancellationToken token) : OperationCanceledException(message, inner, token)
{
    public SpiNandRawModificationState State { get; } = state;
}

/// <summary>A single-use, explicitly confirmed, device-visible W25N01GV raw main+OOB restore plan.</summary>
public sealed class SpiNandRawProgramPlan
{
    private readonly SpiNandBadBlockMap map;
    private readonly string deviceBinding, targetLabel;
    private int started;

    private SpiNandRawProgramPlan(SpiNandProgramProfile profile, SpiNandBadBlockMap map,
        string deviceBinding, string targetLabel, int firstDevicePage, int pageCount, string imageSha256, bool confirmed)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(map);
        if (!confirmed) throw new InvalidOperationException("Confirm the raw NAND device-page range and complete main+OOB image.");
        if (profile.CapacityBytes != 128L * 1024 * 1024 || profile.PageBytes != 2048 ||
            profile.Protocol.OobBytes != 64 || profile.Protocol.PagesPerBlock != 64 || profile.Protocol.BlockCount != 1024)
            throw new NotSupportedException("Raw main+OOB restore is implemented only for the exact W25N01GV 2-KiB+64-byte layout.");
        const int pages = 64 * 1024;
        if (firstDevicePage < 0 || pageCount <= 0 || firstDevicePage >= pages || pageCount > pages - firstDevicePage ||
            firstDevicePage % profile.Protocol.PagesPerBlock != 0 || pageCount % profile.Protocol.PagesPerBlock != 0)
            throw new ArgumentOutOfRangeException(nameof(firstDevicePage), "Raw restore requires a nonempty, whole-block-aligned device-page range.");
        if (imageSha256 is null || imageSha256.Length != 64 || !imageSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("The raw image plan requires the SHA-256 of its complete interleaved main+OOB input.", nameof(imageSha256));
        map.ValidateBinding(profile, deviceBinding, targetLabel);
        int firstBlock = firstDevicePage / profile.Protocol.PagesPerBlock;
        int blockCount = pageCount / profile.Protocol.PagesPerBlock;
        if (map.Markers.Skip(firstBlock).Take(blockCount).Any(marker => marker.IsBad))
            throw new InvalidOperationException("The raw device-page range contains a bad or untrusted block; no skipping or remapping is performed.");

        Profile = profile;
        FirstDevicePage = firstDevicePage;
        PageCount = pageCount;
        RawPageBytes = checked((int)(profile.PageBytes + profile.Protocol.OobBytes));
        ImageByteLength = checked((long)pageCount * RawPageBytes);
        ImageSha256 = imageSha256.ToUpperInvariant();
        DevicePageTargets = Array.AsReadOnly(Enumerable.Range(firstBlock, blockCount)
            .Select(block => new SpiNandRawPageTarget(block, block * profile.Protocol.PagesPerBlock,
                profile.Protocol.PagesPerBlock)).ToArray());
        this.map = map;
        this.deviceBinding = deviceBinding;
        this.targetLabel = targetLabel;
    }

    public SpiNandProgramProfile Profile { get; }
    public int FirstDevicePage { get; }
    public int PageCount { get; }
    public int RawPageBytes { get; }
    public long ImageByteLength { get; }
    public string ImageSha256 { get; }
    public IReadOnlyList<SpiNandRawPageTarget> DevicePageTargets { get; }

    public static SpiNandRawProgramPlan Create(SpiNandProgramProfile profile, SpiNandBadBlockMap map,
        string deviceBinding, string targetLabel, int firstDevicePage, int pageCount, string imageSha256, bool confirmed)
        => new(profile, map, deviceBinding, targetLabel, firstDevicePage, pageCount, imageSha256, confirmed);

    internal void Begin(string currentBinding, string currentTarget)
    {
        if (deviceBinding != currentBinding || targetLabel != currentTarget)
            throw new InvalidOperationException("The raw NAND plan does not match this programmer and target binding.");
        map.ValidateBinding(Profile, currentBinding, currentTarget);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("The raw NAND plan has already started and cannot be retried.");
    }
}

/// <summary>Raw W25N01GV restore writes device-visible pages with on-die ECC disabled; OOB is caller data except the factory marker.</summary>
public static class SpiNandRawProgrammer
{
    private const byte EccEnableMask = 0x10;
    private const byte BufferReadMask = 0x08;
    private const byte OtpEnableMask = 0x40;

    public static async Task<SpiNandRawProgramResult> ProgramAsync(SpiNandRawProgramPlan plan, Stream frozenRawImage,
        long imageOffset, string deviceBinding, string targetLabel, IProgrammerSpiDebugger spi,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(frozenRawImage);
        ArgumentNullException.ThrowIfNull(spi);
        if (!frozenRawImage.CanRead || !frozenRawImage.CanSeek || imageOffset < 0 || imageOffset > frozenRawImage.Length ||
            plan.ImageByteLength > frozenRawImage.Length - imageOffset)
            throw new ArgumentException("The raw image must contain every planned 2112-byte device page.", nameof(frozenRawImage));
        token.ThrowIfCancellationRequested();

        using var snapshot = new FileStream(Path.Combine(Path.GetTempPath(), "nand-raw-" + Guid.NewGuid().ToString("N")),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            frozenRawImage.Position = imageOffset;
            byte[] buffer = new byte[65536];
            for (long remaining = plan.ImageByteLength; remaining > 0;)
            {
                int count = (int)Math.Min(buffer.Length, remaining);
                await frozenRawImage.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                hash.AppendData(buffer, 0, count);
                await snapshot.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                remaining -= count;
            }
            if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), plan.ImageSha256, StringComparison.Ordinal))
                throw new InvalidDataException("The raw main+OOB image does not match the explicitly confirmed SHA-256.");
        }
        await ValidateSourceMarkersAsync(plan, snapshot, token).ConfigureAwait(false);
        snapshot.Position = 0;
        plan.Begin(deviceBinding, targetLabel);

        var bus = new SpiNandDiagnosticBus(plan.Profile.ReadProfile, spi);
        long verified = 0, erasedBlocks = 0, programmedPages = 0;
        int currentPage = plan.FirstDevicePage, possiblyChangedPages = 0;
        byte? lastStatus = null;
        byte? originalConfiguration = null;
        Exception? operationError = null, cleanupError = null;
        try
        {
            await bus.CheckIdAsync(token).ConfigureAwait(false);
            await bus.WaitReadyAsync(token).ConfigureAwait(false);
            byte configuration = await bus.FeatureAsync(0xB0, token).ConfigureAwait(false);
            if ((configuration & OtpEnableMask) != 0)
                throw new NotSupportedException($"Raw main-array restore refuses OTP-E=1 (B0={configuration:X2}).");
            await CheckUnprotectedAsync(bus, token).ConfigureAwait(false);
            SpiNandLutEntry[] lut = await SpiNandDiagnostics.ReadLutAsync(plan.Profile.ReadProfile, spi, token).ConfigureAwait(false);
            if (lut.Any(entry => entry.RawLogical != 0 || entry.RawPhysical != 0))
                throw new NotSupportedException("Raw restore requires an empty hardware BBM LUT; device-page addresses are not treated as die-physical offsets.");

            originalConfiguration = configuration;
            byte rawConfiguration = (byte)((configuration & ~EccEnableMask) | BufferReadMask);
            await bus.SetFeatureAsync(0xB0, rawConfiguration, token).ConfigureAwait(false);
            if (await bus.FeatureAsync(0xB0, token).ConfigureAwait(false) != rawConfiguration)
                throw new IOException($"NAND raw configuration did not read back as B0={rawConfiguration:X2}.");

            // Check every fixed target before the first erase, then check each block again immediately before its erase.
            foreach (SpiNandRawPageTarget target in plan.DevicePageTargets)
                await RequireUntouchedFactoryMarkersAsync(bus, target.FirstDevicePage,
                    plan.Profile.ReadProfile.Protocol.PageReadTimeoutMs, token, status => lastStatus = status).ConfigureAwait(false);

            foreach (SpiNandRawPageTarget target in plan.DevicePageTargets)
            {
                token.ThrowIfCancellationRequested();
                currentPage = target.FirstDevicePage;
                await RequireUntouchedFactoryMarkersAsync(bus, target.FirstDevicePage,
                    plan.Profile.ReadProfile.Protocol.PageReadTimeoutMs, token, status => lastStatus = status).ConfigureAwait(false);
                await CheckUnprotectedAsync(bus, token).ConfigureAwait(false);
                await WriteEnableAsync(bus, token, status => lastStatus = status).ConfigureAwait(false);
                possiblyChangedPages = target.FirstDevicePage + target.PageCount - plan.FirstDevicePage;
                await bus.WriteAsync([plan.Profile.Protocol.EraseOpcode, (byte)(target.FirstDevicePage >> 16),
                    (byte)(target.FirstDevicePage >> 8), (byte)target.FirstDevicePage], token).ConfigureAwait(false);
                lastStatus = await WaitReadyAsync(bus, plan.Profile.Protocol.EraseTimeoutMs, token).ConfigureAwait(false);
                RequireCompleted(lastStatus.Value, plan.Profile.Protocol.EraseFailMask, "erase");

                for (int pageOffset = 0; pageOffset < target.PageCount; pageOffset++)
                {
                    int page = target.FirstDevicePage + pageOffset;
                byte[] erased = await ReadRawPageAsync(bus, page, plan.Profile.ReadProfile.Protocol.PageReadTimeoutMs,
                    token, status => lastStatus = status).ConfigureAwait(false);
                    if (erased.Any(value => value != 0xFF))
                        throw new IOException($"Raw NAND erase verification failed at device page 0x{page:X}.");
                }
                erasedBlocks++;

                byte[] pageData = new byte[plan.RawPageBytes];
                for (int pageOffset = 0; pageOffset < target.PageCount; pageOffset++)
                {
                    token.ThrowIfCancellationRequested();
                    currentPage = target.FirstDevicePage + pageOffset;
                    await snapshot.ReadExactlyAsync(pageData, token).ConfigureAwait(false);
                    await CheckUnprotectedAsync(bus, token).ConfigureAwait(false);
                    await WriteEnableAsync(bus, token, status => lastStatus = status).ConfigureAwait(false);
                    byte[] load = new byte[pageData.Length + 3];
                    load[0] = plan.Profile.Protocol.ProgramLoadOpcode;
                    pageData.CopyTo(load, 3);
                    await bus.WriteAsync(load, token).ConfigureAwait(false);
                    await RequireWelAsync(bus, token, status => lastStatus = status).ConfigureAwait(false);
                    await bus.WriteAsync([plan.Profile.Protocol.ProgramExecuteOpcode, (byte)(currentPage >> 16),
                        (byte)(currentPage >> 8), (byte)currentPage], token).ConfigureAwait(false);
                    lastStatus = await WaitReadyAsync(bus, plan.Profile.Protocol.ProgramTimeoutMs, token).ConfigureAwait(false);
                    RequireCompleted(lastStatus.Value, plan.Profile.Protocol.ProgramFailMask, "raw page program");
                    byte[] actual = await ReadRawPageAsync(bus, currentPage, plan.Profile.ReadProfile.Protocol.PageReadTimeoutMs,
                        token, status => lastStatus = status).ConfigureAwait(false);
                    if (!pageData.AsSpan().SequenceEqual(actual))
                        throw new IOException($"Raw main+OOB verification failed at device page 0x{currentPage:X}; the page will not be retried.");
                    programmedPages++;
                    verified += plan.RawPageBytes;
                    progress?.Report(verified);
                }
            }
        }
        catch (Exception error) { operationError = error; }
        finally
        {
            try { await bus.WriteAsync([plan.Profile.Protocol.WriteDisableOpcode], CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { cleanupError = error; }
            if (originalConfiguration is byte original)
            {
                try
                {
                    await bus.SetFeatureAsync(0xB0, original, CancellationToken.None).ConfigureAwait(false);
                    byte restored = await bus.FeatureAsync(0xB0, CancellationToken.None).ConfigureAwait(false);
                    if (restored != original)
                        throw new IOException($"NAND B0 restoration readback mismatch; expected {original:X2}.");
                }
                catch (Exception error) { cleanupError = cleanupError is null ? error : new AggregateException(cleanupError, error); }
            }
        }

        if (operationError is not null || cleanupError is not null)
        {
            Exception cause = operationError is null ? cleanupError! : cleanupError is null
                ? operationError : new AggregateException(operationError, cleanupError);
            var state = new SpiNandRawModificationState(plan.FirstDevicePage, possiblyChangedPages, verified, currentPage);
            string message = $"Raw NAND restore failed at device page 0x{currentPage:X}; {verified:N0} main+OOB bytes verified, up to {possiblyChangedPages:N0} device pages may have changed: {cause.Message}";
            if (cause is OperationCanceledException canceled)
                throw new SpiNandRawProgrammingCanceledException(message, state, canceled, token);
            throw new SpiNandRawProgrammingException(message, state, lastStatus, cause);
        }

        return new SpiNandRawProgramResult(verified, erasedBlocks, programmedPages);
    }

    private static async Task ValidateSourceMarkersAsync(SpiNandRawProgramPlan plan, Stream snapshot, CancellationToken token)
    {
        byte[] firstPage = new byte[plan.RawPageBytes];
        foreach (SpiNandRawPageTarget target in plan.DevicePageTargets)
        {
            token.ThrowIfCancellationRequested();
            snapshot.Position = (long)(target.FirstDevicePage - plan.FirstDevicePage) * plan.RawPageBytes;
            await snapshot.ReadExactlyAsync(firstPage, token).ConfigureAwait(false);
            if (firstPage[0] != 0xFF || firstPage[2048] != 0xFF || firstPage[2049] != 0xFF)
                throw new InvalidDataException($"Raw input contains non-erased factory marker bytes at device block {target.DeviceBlock}; restore is refused before hardware access.");
        }
    }

    private static async Task CheckUnprotectedAsync(SpiNandDiagnosticBus bus, CancellationToken token)
    {
        byte protection = await bus.FeatureAsync(0xA0, token).ConfigureAwait(false);
        if ((protection & 0xFB) != 0)
            throw new InvalidOperationException($"NAND protection register A0 is {protection:X2}; BP, SRP and WP-E must be clear before raw restore.");
    }

    private static async Task RequireUntouchedFactoryMarkersAsync(SpiNandDiagnosticBus bus, int page, int timeoutMs,
        CancellationToken token, Action<byte> statusRead)
    {
        byte[] firstPage = await ReadRawPageAsync(bus, page, timeoutMs, token, statusRead).ConfigureAwait(false);
        if (firstPage[0] != 0xFF || firstPage[2048] != 0xFF || firstPage[2049] != 0xFF)
            throw new IOException($"Raw target block at device page 0x{page:X} has a non-erased first-page factory marker; no erase was sent for it.");
    }

    private static async Task<byte[]> ReadRawPageAsync(SpiNandDiagnosticBus bus, int page, int timeoutMs, CancellationToken token,
        Action<byte> statusRead)
    {
        await bus.WriteAsync([0x13, (byte)(page >> 16), (byte)(page >> 8), (byte)page], token).ConfigureAwait(false);
        statusRead(await WaitReadyAsync(bus, timeoutMs, token).ConfigureAwait(false));
        byte[] raw = await bus.ReadAsync([0x03, 0x00, 0x00, 0x00], 2112, token).ConfigureAwait(false);
        if (raw.Length != 2112) throw new IOException($"Short raw read at device page 0x{page:X}.");
        return raw;
    }

    private static async Task WriteEnableAsync(SpiNandDiagnosticBus bus, CancellationToken token, Action<byte> statusRead)
    {
        await bus.WaitReadyAsync(token).ConfigureAwait(false);
        await bus.WriteAsync([0x06], token).ConfigureAwait(false);
        await RequireWelAsync(bus, token, statusRead).ConfigureAwait(false);
    }

    private static async Task RequireWelAsync(SpiNandDiagnosticBus bus, CancellationToken token, Action<byte> statusRead)
    {
        byte status = await bus.FeatureAsync(0xC0, token).ConfigureAwait(false);
        statusRead(status);
        if ((status & 0x03) != 0x02) throw new IOException($"NAND WEL is not set or BUSY is set (C0={status:X2}).");
    }

    private static async Task<byte> WaitReadyAsync(SpiNandDiagnosticBus bus, int timeoutMs, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            byte status = await bus.FeatureAsync(0xC0, token).ConfigureAwait(false);
            if ((status & 1) == 0) return status;
            if (timer.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException($"NAND BUSY did not clear within {timeoutMs} ms.");
            await Task.Delay(1, token).ConfigureAwait(false);
        }
    }

    private static void RequireCompleted(byte status, byte failMask, string operation)
    {
        if ((status & (failMask | 0x03)) != 0)
            throw new IOException($"NAND {operation} failed or did not clear BUSY/WEL (C0={status:X2}).");
    }
}
