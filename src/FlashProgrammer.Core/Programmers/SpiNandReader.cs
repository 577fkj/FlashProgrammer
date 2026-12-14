using System.Diagnostics;
using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

/// <summary>Validated main-area reads for the exact EFAA21 buffer-mode device.</summary>
public sealed class SpiNandReadProfile
{
    private static readonly byte[] SupportedId = [0xEF, 0xAA, 0x21];
    private static readonly (byte Index, int Hertz)[] ClockOptions =
        [(0, 60_000_000), (1, 30_000_000), (2, 15_000_000), (3, 7_500_000),
         (4, 3_750_000), (5, 1_875_000), (6, 937_500), (7, 468_750)];

    private SpiNandReadProfile(ChipCatalog catalog, ChipEntry chip, SpiNandReadProtocol protocol, int maximumClockHz)
    {
        ChipKey = chip.Key;
        CatalogSha256 = catalog.Sha256;
        CapacityBytes = chip.CapacityBytes;
        PageBytes = chip.PageBytes;
        Protocol = protocol;
        (ClockIndex, ActualClockHz) = ClockOptions.FirstOrDefault(option => option.Hertz <= Math.Min(chip.ClockHz, maximumClockHz));
        if (ActualClockHz == 0)
            throw new NotSupportedException($"The CH347 standard SPI clock cannot stay at or below {chip.ClockHz} Hz.");
        Validate();
    }

    public string ChipKey { get; }
    public string CatalogSha256 { get; }
    public long CapacityBytes { get; }
    public long PageBytes { get; }
    public byte ClockIndex { get; }
    public int ActualClockHz { get; }
    public SpiNandReadProtocol Protocol { get; }

    public static SpiNandReadProfile FromCatalog(ChipCatalog catalog, ChipEntry chip, int maximumClockHz = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(chip);
        if (!catalog.Chips.Any(candidate => ReferenceEquals(candidate, chip)))
            throw new ArgumentException("The chip entry is not from this catalog snapshot.", nameof(chip));
        if (chip.Bus != "SPI_NAND" || !chip.HasExactIdMatch(SupportedId))
            throw new NotSupportedException("The read-only SPI NAND subset requires an exact EFAA21 catalog ID.");
        return new SpiNandReadProfile(catalog, chip, chip.SpiNandReadProtocol
            ?? throw new NotSupportedException("The selected chip has no validated SPI NAND read protocol."), maximumClockHz);
    }

    internal static bool MatchesSupportedId(byte[] response) => response.AsSpan().SequenceEqual(SupportedId);

    internal void ValidateRange(long address, long length)
    {
        if (address < 0 || address >= CapacityBytes || length <= 0 || length > CapacityBytes - address)
            throw new ArgumentOutOfRangeException(nameof(address), "The requested NAND main-area range must be nonempty and within the selected chip capacity.");
    }

    private void Validate()
    {
        SpiNandReadProtocol p = Protocol;
        if (CapacityBytes != 128L << 20 || PageBytes != 2048 ||
            p.ReadIdOpcode != 0x9F || p.ReadIdDummyBytes != 1 || p.ReadIdLength != 3 ||
            p.RowAddressBytes != 3 || p.ColumnAddressBytes != 2 || p.ReadCacheDummyBytes != 1 ||
            p.PageReadOpcode != 0x13 || p.ReadCacheOpcode != 0x03 || p.ReadFeatureOpcode != 0x0F ||
            p.StatusRegister != 0xC0 || p.BusyMask != 0x01 || p.PageReadTimeoutMs <= 0 ||
            p.BufferMode != new NandFeatureSetting(0xB0, 0x08, 0x08) ||
            p.EccEnable != new NandFeatureSetting(0xB0, 0x10, 0x10) ||
            p.EccStatusRegister != 0xC0 || p.EccStatusMask != 0x30 ||
            !p.EccCleanValues.SequenceEqual(new byte[] { 0x00 }) ||
            !p.EccCorrectedValues.SequenceEqual(new byte[] { 0x10 }) ||
            !p.EccUncorrectableValues.Order().SequenceEqual(new byte[] { 0x20, 0x30 }))
            throw new NotSupportedException("The validated SPI NAND profile does not match the bounded EFAA21 read-only protocol.");
    }
}

public sealed record SpiNandReadResult(long BytesWritten, long PagesRead, long CorrectedPages);
public sealed record SpiNandReadOptions(bool DisableEcc = false, bool IgnoreEccErrors = false, bool StopOnBadBlock = false);

public sealed class SpiNandReadException : IOException
{
    public SpiNandReadException(string message, long bytesWritten, long failingPage, byte? status,
        Exception innerException) : base(message, innerException)
    {
        BytesWritten = bytesWritten;
        FailingPage = failingPage;
        Status = status;
    }

    public long BytesWritten { get; }
    public long FailingPage { get; }
    public byte? Status { get; }
}

/// <summary>
/// Device-visible main-area reads, with no bad-block skipping or assumptions about LUT mappings.
/// The caller holds an exclusive device-operation lease and owns partial-output handling.
/// </summary>
public static class SpiNandReader
{
    public static async Task<SpiNandReadResult> ReadMainAsync(SpiNandReadProfile profile,
        long address, long length, Stream destination, IProgrammerSpiDebugger spi,
        IProgress<long>? progress = null, CancellationToken token = default,
        SpiNandReadOptions? options = null, bool includeOob = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(spi);
        token.ThrowIfCancellationRequested();
        profile.ValidateRange(address, length);
        if (includeOob && (address % profile.PageBytes != 0 || length % profile.PageBytes != 0))
            throw new ArgumentException("Main+OOB reads require complete pages.", nameof(length));
        options ??= new();
        if (!destination.CanWrite)
            throw new ArgumentException("The destination stream must be writable.", nameof(destination));
        if (!spi.CanDebugSpi)
            throw new InvalidOperationException("The active programmer does not expose SPI transfers.");

        var settings = new SpiDebugSettings(Clock: profile.ClockIndex);
        var bus = new ReadBus(profile, spi, settings);
        long completed = 0, pagesRead = 0, correctedPages = 0;
        long currentPage = address / profile.PageBytes;
        byte? status = null;
        byte? restoreFeatures = null;
        Exception? failure = null;
        try
        {
            byte[] id = await bus.ReadAsync([profile.Protocol.ReadIdOpcode, 0x00], 3, token).ConfigureAwait(false);
            if (!SpiNandReadProfile.MatchesSupportedId(id))
                throw new IOException($"SPI NAND Read-ID returned {Convert.ToHexString(id)}; exact EFAA21 is required.");
            await bus.WaitReadyAsync(token).ConfigureAwait(false);
            byte features = await bus.FeatureAsync(profile.Protocol.BufferMode.Register, token).ConfigureAwait(false);
            byte expectedFeatures = (byte)(profile.Protocol.BufferMode.Value | profile.Protocol.EccEnable.Value);
            // Other B0 bits may select a different array or mode; this subset never changes them.
            if (features != expectedFeatures && !(options.DisableEcc && features == (expectedFeatures & ~0x10)))
                throw new NotSupportedException($"SPI NAND B0 is 0x{features:X2}; this read requires normal buffer mode with ECC enabled, or ECC disabled explicitly.");
            if (options.DisableEcc && (features & 0x10) != 0)
            {
                restoreFeatures = features;
                await bus.SetFeatureAsync(0xB0, (byte)(features & ~0x10), token).ConfigureAwait(false);
            }

            long checkedBlock = -1;
            while (includeOob ? pagesRead * profile.PageBytes < length : completed < length)
            {
                token.ThrowIfCancellationRequested();
                long currentAddress = address + (includeOob ? pagesRead * profile.PageBytes : completed);
                currentPage = currentAddress / profile.PageBytes;
                int column = (int)(currentAddress % profile.PageBytes);
                int count = includeOob ? 2112 : (int)Math.Min(profile.PageBytes - column, length - completed);
                long block = currentPage / 64;
                status = null;
                if (options.StopOnBadBlock && checkedBlock != block)
                {
                    long firstPage = block * 64;
                    await bus.WriteAsync([0x13, (byte)(firstPage >> 16), (byte)(firstPage >> 8), (byte)firstPage], token).ConfigureAwait(false);
                    await bus.WaitReadyAsync(token).ConfigureAwait(false);
                    byte[] marker = await bus.ReadAsync([0x03, 0x08, 0, 0], 2, token).ConfigureAwait(false);
                    if (marker[0] != 0xFF || marker[1] != 0xFF) throw new IOException($"NAND block {block} has a bad-block marker.");
                    checkedBlock = block;
                }
                await bus.WriteAsync([profile.Protocol.PageReadOpcode,
                    (byte)(currentPage >> 16), (byte)(currentPage >> 8), (byte)currentPage], token).ConfigureAwait(false);
                status = await bus.WaitReadyAsync(token).ConfigureAwait(false);
                byte ecc = (byte)(status.Value & profile.Protocol.EccStatusMask);
                if (!options.DisableEcc && !options.IgnoreEccErrors && (profile.Protocol.EccUncorrectableValues.Contains(ecc) ||
                    !profile.Protocol.EccCleanValues.Contains(ecc) && !profile.Protocol.EccCorrectedValues.Contains(ecc)))
                    throw new IOException($"SPI NAND page 0x{currentPage:X} has an uncorrectable or unsupported ECC status (raw C0=0x{status.Value:X2}).");
                byte[] data = await bus.ReadAsync([profile.Protocol.ReadCacheOpcode,
                    (byte)(column >> 8), (byte)column, 0x00], count, token).ConfigureAwait(false);
                await destination.WriteAsync(data, token).ConfigureAwait(false);
                completed += count;
                pagesRead++;
                if (!options.DisableEcc && profile.Protocol.EccCorrectedValues.Contains(ecc)) correctedPages++;
                progress?.Report(completed);
            }
            return new SpiNandReadResult(completed, pagesRead, correctedPages);
        }
        catch (OperationCanceledException error) { failure = error; throw; }
        catch (Exception error)
        {
            failure = new SpiNandReadException($"SPI NAND read failed after {completed:N0} bytes at page 0x{currentPage:X}: {error.Message}",
                completed, currentPage, status, error);
            throw failure;
        }
        finally
        {
            if (restoreFeatures is byte original)
            {
                try { await bus.SetFeatureAsync(0xB0, original, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanup)
                {
                    if (failure is not null) throw new AggregateException("NAND read and ECC restoration failed.", failure, cleanup);
                    throw new IOException("NAND ECC restoration failed.", cleanup);
                }
            }
        }
    }

    private sealed class ReadBus(SpiNandReadProfile profile, IProgrammerSpiDebugger spi, SpiDebugSettings settings)
    {
        public Task<byte[]> ReadAsync(byte[] prefix, int count, CancellationToken token)
            => TransferAsync(SpiTransferKind.CommandRead, prefix, count, token);

        public async Task WriteAsync(byte[] command, CancellationToken token)
            => _ = await TransferAsync(SpiTransferKind.Write, command, 0, token).ConfigureAwait(false);

        public async Task<byte> FeatureAsync(byte register, CancellationToken token)
            => (await ReadAsync([profile.Protocol.ReadFeatureOpcode, register], 1, token).ConfigureAwait(false))[0];

        public async Task SetFeatureAsync(byte register, byte value, CancellationToken token)
        {
            await WaitReadyAsync(token).ConfigureAwait(false);
            await WriteAsync([0x1F, register, value], token).ConfigureAwait(false);
            await WaitReadyAsync(token).ConfigureAwait(false);
            if (await FeatureAsync(register, token).ConfigureAwait(false) != value)
                throw new IOException("NAND feature readback mismatch.");
        }

        public async Task<byte> WaitReadyAsync(CancellationToken token)
        {
            var timer = Stopwatch.StartNew();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                byte status = await FeatureAsync(profile.Protocol.StatusRegister, token).ConfigureAwait(false);
                if ((status & profile.Protocol.BusyMask) == 0) return status;
                if (timer.ElapsedMilliseconds >= profile.Protocol.PageReadTimeoutMs)
                    throw new TimeoutException($"SPI NAND BUSY did not clear within {profile.Protocol.PageReadTimeoutMs} ms.");
                await Task.Delay(1, token).ConfigureAwait(false);
            }
        }

        private async Task<byte[]> TransferAsync(SpiTransferKind kind, byte[] output, int inputLength, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (output.Length + inputLength > 4096)
                throw new InvalidOperationException("SPI NAND read transaction exceeds the 4096-byte limit.");
            byte[] response = await spi.ExecuteSpiTransferAsync(kind, output, inputLength, settings, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (response is null || response.Length != inputLength)
                throw new IOException($"SPI NAND transfer returned {response?.Length ?? 0} of {inputLength} requested bytes.");
            return response;
        }
    }
}
