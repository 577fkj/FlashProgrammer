using System.Buffers.Binary;
using System.Diagnostics;

namespace FlashProgrammer.Core.Programmers;

public sealed record SpiNandLutEntry(int Slot, bool Enabled, bool Invalid, int LogicalBlock, int PhysicalBlock,
    ushort RawLogical, ushort RawPhysical);
public sealed record SpiNandLogicalSegment(long LogicalAddress, long DeviceAddress, long Length);

/// <summary>Fixed ascending good-block mapping from one complete, target-bound bad-block scan.</summary>
public sealed class SpiNandLogicalReadPlan
{
    private SpiNandLogicalReadPlan(SpiNandProgramProfile profile, SpiNandBadBlockMap map,
        string binding, string target, long address, long length)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(map);
        map.ValidateBinding(profile, binding, target);
        int[] good = map.Markers.Where(marker => !marker.IsBad).Select(marker => marker.Block).ToArray();
        CapacityBytes = good.Length * profile.BlockBytes;
        if (address < 0 || length <= 0 || address >= CapacityBytes || length > CapacityBytes - address)
            throw new ArgumentOutOfRangeException(nameof(address), "Logical NAND range exceeds the fixed good-block capacity.");
        var segments = new List<SpiNandLogicalSegment>();
        for (long completed = 0; completed < length;)
        {
            long logical = address + completed;
            long offset = logical % profile.BlockBytes;
            long count = Math.Min(profile.BlockBytes - offset, length - completed);
            segments.Add(new(logical, good[(int)(logical / profile.BlockBytes)] * profile.BlockBytes + offset, count));
            completed += count;
        }
        Profile = profile; Address = address; Length = length; Segments = segments.AsReadOnly();
    }
    public SpiNandProgramProfile Profile { get; }
    public long CapacityBytes { get; }
    public long Address { get; }
    public long Length { get; }
    public IReadOnlyList<SpiNandLogicalSegment> Segments { get; }
    public static SpiNandLogicalReadPlan Create(SpiNandProgramProfile profile, SpiNandBadBlockMap map,
        string deviceBinding, string targetLabel, long address, long length)
        => new(profile, map, deviceBinding, targetLabel, address, length);
}

public static class SpiNandDiagnostics
{
    public static async Task<SpiNandBadBlockMap> ScanBadBlocksAsync(SpiNandProgramProfile profile,
        string deviceBinding, IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceBinding);
        if ((await ReadLutAsync(profile.ReadProfile, spi, token).ConfigureAwait(false))
            .Any(entry => entry.RawLogical != 0 || entry.RawPhysical != 0))
            throw new NotSupportedException("Bad-block scanning requires an unused hardware LUT.");
        var bus = new SpiNandDiagnosticBus(profile.ReadProfile, spi);
        byte config = await bus.FeatureAsync(0xB0, token).ConfigureAwait(false);
        if (config is not (0x18 or 0x08)) throw new NotSupportedException("Bad-block scanning requires normal main-array buffer mode.");
        Exception? failure = null;
        try
        {
            if (config != 0x08) await bus.SetFeatureAsync(0xB0, 0x08, token).ConfigureAwait(false);
            var markers = new SpiNandBlockMarker[profile.Protocol.BlockCount];
            for (int block = 0; block < markers.Length; block++)
            {
                int page = block * profile.Protocol.PagesPerBlock;
                await bus.WriteAsync([0x13, (byte)(page >> 16), (byte)(page >> 8), (byte)page], token).ConfigureAwait(false);
                await bus.WaitReadyAsync(token).ConfigureAwait(false);
                byte[] marker = await bus.ReadAsync([0x03, 0x08, 0, 0], 2, token).ConfigureAwait(false);
                markers[block] = new(block, 0xFF, marker[0], marker[1], 0);
                progress?.Report(block + 1);
            }
            return SpiNandBadBlockMap.CreateCurrent(profile, deviceBinding, markers);
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            if (config != 0x08)
            {
                try { await bus.SetFeatureAsync(0xB0, config, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanup)
                {
                    if (failure is not null) throw new AggregateException("NAND scan and ECC restoration failed.", failure, cleanup);
                    throw new IOException("NAND scan ECC restoration failed.", cleanup);
                }
            }
        }
    }

    public static async Task<SpiNandLutEntry[]> ReadLutAsync(SpiNandReadProfile profile,
        IProgrammerSpiDebugger spi, CancellationToken token = default)
    {
        var bus = new SpiNandDiagnosticBus(profile, spi);
        await bus.CheckIdAsync(token).ConfigureAwait(false);
        await bus.WaitReadyAsync(token).ConfigureAwait(false);
        return DecodeLut(await bus.ReadAsync([0xA5, 0], 80, token).ConfigureAwait(false));
    }

    public static SpiNandLutEntry[] DecodeLut(byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Length != 80) throw new InvalidDataException("W25N01GV LUT must contain twenty four-byte entries.");
        var result = new SpiNandLutEntry[20];
        var logicalBlocks = new HashSet<int>(); var physicalBlocks = new HashSet<int>();
        for (int i = 0; i < result.Length; i++)
        {
            ushort lba = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(i * 4, 2));
            ushort pba = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(i * 4 + 2, 2));
            bool enabled = (lba & 0x8000) != 0, invalid = (lba & 0x4000) != 0;
            if ((lba & 0x3C00) != 0 || pba > 1023 || !enabled && (lba != 0 || pba != 0))
                throw new InvalidDataException($"Unsupported NAND LUT encoding at slot {i}.");
            int logical = lba & 1023;
            if (enabled && !invalid && (!logicalBlocks.Add(logical) || !physicalBlocks.Add(pba)))
                throw new InvalidDataException("NAND LUT has duplicate active logical or physical blocks.");
            result[i] = new(i, enabled, invalid, logical, pba, lba, pba);
        }
        return result;
    }

    public static Task<SpiNandReadResult> ReadPagesAsync(SpiNandReadProfile profile,
        int firstPage, int pageCount, Stream destination, bool rawWithEccDisabled,
        IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default,
        bool ignoreEccErrors = false, bool stopOnBadBlock = false)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("Destination must be writable.", nameof(destination));
        if (firstPage < 0 || pageCount < 1 || firstPage >= 65536 || pageCount > 65536 - firstPage)
            throw new ArgumentOutOfRangeException(nameof(firstPage));
        return SpiNandReader.ReadMainAsync(profile, firstPage * profile.PageBytes, pageCount * profile.PageBytes,
            destination, spi, progress, token, new(rawWithEccDisabled, ignoreEccErrors, stopOnBadBlock), includeOob: true);
    }

    public static async Task<SpiNandReadResult> ReadLogicalMainAsync(SpiNandLogicalReadPlan plan, Stream destination,
        IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default,
        SpiNandReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(plan); ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("Destination must be writable.", nameof(destination));
        SpiNandLutEntry[] lut = await ReadLutAsync(plan.Profile.ReadProfile, spi, token).ConfigureAwait(false);
        if (lut.Any(entry => entry.RawLogical != 0 || entry.RawPhysical != 0))
            throw new NotSupportedException("Fixed good-block logical mapping requires an unused hardware LUT; no LUT bypass is assumed.");
        long completed = 0, pages = 0, corrected = 0;
        foreach (SpiNandLogicalSegment segment in plan.Segments)
        {
            var bus = new SpiNandDiagnosticBus(plan.Profile.ReadProfile, spi);
            byte config = await bus.FeatureAsync(0xB0, token).ConfigureAwait(false);
            if (config != 0x18 && !(options?.DisableEcc == true && config == 0x08))
                throw new NotSupportedException("Logical NAND reads require normal buffer mode with ECC enabled, or ECC disabled explicitly.");
            int blockPage = (int)(segment.DeviceAddress / plan.Profile.BlockBytes * plan.Profile.Protocol.PagesPerBlock);
            await bus.WriteAsync([0x13, 0, (byte)(blockPage >> 8), (byte)blockPage], token).ConfigureAwait(false);
            await bus.WaitReadyAsync(token).ConfigureAwait(false);
            byte[] marker = await bus.ReadAsync([0x03, 0x08, 0, 0], 2, token).ConfigureAwait(false);
            if (marker[0] != 0xFF || marker[1] != 0xFF) throw new IOException("A mapped NAND block now has a bad-block spare marker; the fixed logical plan stops without skipping or changing addresses.");
            long baseCompleted = completed;
            var segmentProgress = progress is null ? null : new ForwardProgress(value => progress.Report(baseCompleted + value));
            SpiNandReadResult result;
            try
            {
                result = await SpiNandReader.ReadMainAsync(plan.Profile.ReadProfile, segment.DeviceAddress,
                    segment.Length, destination, spi, segmentProgress, token, options).ConfigureAwait(false);
            }
            catch (SpiNandReadException error)
            {
                throw new SpiNandReadException($"Fixed logical NAND read failed after {completed + error.BytesWritten:N0} bytes: {error.Message}",
                    completed + error.BytesWritten, error.FailingPage, error.Status, error);
            }
            completed += result.BytesWritten; pages += result.PagesRead; corrected += result.CorrectedPages;
        }
        return new(completed, pages, corrected);
    }
    private sealed class ForwardProgress(Action<long> report) : IProgress<long> { public void Report(long value) => report(value); }
}

internal sealed class SpiNandDiagnosticBus
{
    private readonly SpiNandReadProfile profile;
    private readonly IProgrammerSpiDebugger spi;
    public SpiNandDiagnosticBus(SpiNandReadProfile profile, IProgrammerSpiDebugger spi)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(spi);
        this.profile = profile; this.spi = spi;
    }
    public async Task CheckIdAsync(CancellationToken token)
    {
        byte[] id = await ReadAsync([0x9F, 0], 3, token).ConfigureAwait(false);
        if (!SpiNandReadProfile.MatchesSupportedId(id)) throw new IOException("NAND fresh ID is not EFAA21.");
    }
    public async Task<byte> FeatureAsync(byte register, CancellationToken token)
        => (await ReadAsync([0x0F, register], 1, token).ConfigureAwait(false))[0];
    public async Task<byte> WaitReadyAsync(CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            byte status = await FeatureAsync(0xC0, token).ConfigureAwait(false);
            if ((status & 1) == 0) return status;
            if (timer.ElapsedMilliseconds >= profile.Protocol.PageReadTimeoutMs) throw new TimeoutException("NAND BUSY timeout.");
            await Task.Delay(1, token).ConfigureAwait(false);
        }
    }
    public async Task SetFeatureAsync(byte register, byte value, CancellationToken token)
    {
        await WaitReadyAsync(token).ConfigureAwait(false);
        await WriteAsync([0x1F, register, value], token).ConfigureAwait(false);
        await WaitReadyAsync(token).ConfigureAwait(false);
        if (await FeatureAsync(register, token).ConfigureAwait(false) != value) throw new IOException($"NAND {register:X2} volatile write readback mismatch.");
    }
    public Task<byte[]> ReadAsync(byte[] output, int count, CancellationToken token)
        => TransferAsync(SpiTransferKind.CommandRead, output, count, token);
    public async Task WriteAsync(byte[] output, CancellationToken token)
        => _ = await TransferAsync(SpiTransferKind.Write, output, 0, token).ConfigureAwait(false);
    private async Task<byte[]> TransferAsync(SpiTransferKind kind, byte[] output, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!spi.CanDebugSpi) throw new InvalidOperationException("The active programmer does not expose SPI transfers.");
        if (output.Length + count > 4096) throw new InvalidOperationException("NAND diagnostic transaction exceeds 4096 bytes.");
        byte[] data = await spi.ExecuteSpiTransferAsync(kind, output, count, new SpiDebugSettings(Clock: profile.ClockIndex), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (data is null || data.Length != count) throw new IOException("NAND diagnostic SPI response length is incorrect.");
        return data;
    }
}
