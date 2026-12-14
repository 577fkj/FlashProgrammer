using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlashProgrammer.Chips;

namespace FlashProgrammer.Core.Programmers;

/// <summary>Exact W25N01GV main-area programming.</summary>
public sealed class SpiNandProgramProfile
{
    private SpiNandProgramProfile(ChipCatalog catalog, ChipEntry chip, int maximumClockHz)
    {
        ReadProfile = SpiNandReadProfile.FromCatalog(catalog, chip, maximumClockHz);
        Protocol = chip.SpiNandProgrammingProtocol
            ?? throw new NotSupportedException("The selected NAND has no explicit programming layout.");
        if (!chip.WritesAllowed) throw new InvalidOperationException(chip.WriteBlockedReason);
        SpiNandProgrammingProtocol p = Protocol;
        if (p.Strategy != "w25n01gv-main-v1" || p.ProtectionRegister != 0xA0 || p.ProtectionValue != 0 ||
            p.WriteDisableOpcode != 0x04 || p.ProgramLoadOpcode != 0x02 || p.ProgramExecuteOpcode != 0x10 ||
            p.WriteEnableOpcode != 0x06 || p.WelMask != 0x02 || p.ProgramFailMask != 0x08 || p.EraseFailMask != 0x04 ||
            p.EraseOpcode != 0xD8 || p.ProgramTimeoutMs <= 0 || p.EraseTimeoutMs <= 0 ||
            p.PagesPerBlock != 64 || p.BlockCount != 1024 || p.OobBytes != 64 || p.EccStepBytes != 512 || p.EccStrengthBits != 1 ||
            p.LutEntries != 20 || p.LutDummyBytes != 1 || p.LutReadOpcode != 0xA5 || p.LutEntryBytes != 4 ||
            p.LutEncoding != "be16-lba15-enable-lba14-invalid-be16-pba" || p.LutUnusedEntry != "00000000" ||
            !p.ScanPages.SequenceEqual(new long[] { 0 }) ||
            !p.Markers.OrderBy(m => m.Area).SequenceEqual(new[] { new NandMarkerRegion("main", 0, 1), new NandMarkerRegion("oob", 0, 2) }))
            throw new NotSupportedException("The selected NAND layout is not the exact supported W25N01GV main-area strategy.");
    }

    public SpiNandReadProfile ReadProfile { get; }
    public SpiNandProgrammingProtocol Protocol { get; }
    public string ChipKey => ReadProfile.ChipKey;
    public string CatalogSha256 => ReadProfile.CatalogSha256;
    public long CapacityBytes => ReadProfile.CapacityBytes;
    public long PageBytes => ReadProfile.PageBytes;
    public long BlockBytes => PageBytes * Protocol.PagesPerBlock;

    public static SpiNandProgramProfile FromCatalog(ChipCatalog catalog, ChipEntry chip, int maximumClockHz = int.MaxValue)
        => new(catalog, chip, maximumClockHz);
}

public sealed record SpiNandBlockMarker(int Block, byte Main0, byte Spare0, [property: JsonRequired] byte Spare1, byte EccStatus)
{
    public bool IsBad => Main0 != 0xFF || Spare0 != 0xFF || Spare1 != 0xFF || (EccStatus & 0x30) != 0;
}

public enum SpiNandBadBlockMapOrigin { FactoryMarkerScanBeforeFirstModification = 1, CurrentSpareMarkerScan = 2 }

/// <summary>A complete target-bound bad-block scan with its marker source recorded.</summary>
public sealed class SpiNandBadBlockMap
{
    private sealed record Snapshot(int Version, string ChipKey, string CatalogSha256, string JedecId,
        long CapacityBytes, int PageBytes, int PagesPerBlock, string DeviceBinding, string TargetLabel,
        SpiNandBadBlockMapOrigin Origin, bool FactoryMarkersIntactConfirmed, DateTimeOffset CapturedUtc,
        string LutHex, SpiNandBlockMarker[] Markers);

    private readonly Snapshot snapshot;
    private SpiNandBadBlockMap(Snapshot snapshot)
    {
        this.snapshot = snapshot;
        if (snapshot.Version != 3 || snapshot.JedecId != "EFAA21" || snapshot.CapacityBytes != 128L << 20 ||
            snapshot.PageBytes != 2048 || snapshot.PagesPerBlock != 64 ||
            !(snapshot.Origin == SpiNandBadBlockMapOrigin.FactoryMarkerScanBeforeFirstModification &&
                snapshot.FactoryMarkersIntactConfirmed && !string.IsNullOrWhiteSpace(snapshot.TargetLabel) ||
                snapshot.Origin == SpiNandBadBlockMapOrigin.CurrentSpareMarkerScan && !snapshot.FactoryMarkersIntactConfirmed) ||
            string.IsNullOrWhiteSpace(snapshot.DeviceBinding) || string.IsNullOrWhiteSpace(snapshot.ChipKey) ||
            snapshot.CatalogSha256?.Length != 64 || snapshot.LutHex != new string('0', 160) ||
            snapshot.Markers is null || snapshot.Markers.Length != 1024 ||
            snapshot.Markers.Where((marker, index) => marker is null || marker.Block != index || (marker.EccStatus & 0xCF) != 0).Any())
            throw new InvalidDataException("The NAND bad-block map is not a complete supported marker scan.");
        Markers = Array.AsReadOnly(snapshot.Markers);
    }

    public string ChipKey => snapshot.ChipKey;
    public string CatalogSha256 => snapshot.CatalogSha256;
    public string DeviceBinding => snapshot.DeviceBinding;
    public string TargetLabel => snapshot.TargetLabel;
    public SpiNandBadBlockMapOrigin Origin => snapshot.Origin;
    public bool FactoryMarkersIntactConfirmed => snapshot.FactoryMarkersIntactConfirmed;
    public DateTimeOffset CapturedUtc => snapshot.CapturedUtc;
    public IReadOnlyList<SpiNandBlockMarker> Markers { get; }
    public int BadBlockCount => Markers.Count(marker => marker.IsBad);

    internal static SpiNandBadBlockMap Create(SpiNandProgramProfile profile, string deviceBinding,
        string targetLabel, SpiNandBlockMarker[] markers) => new(new Snapshot(3, profile.ChipKey,
            profile.CatalogSha256, "EFAA21", profile.CapacityBytes, (int)profile.PageBytes,
            profile.Protocol.PagesPerBlock, deviceBinding, targetLabel,
            SpiNandBadBlockMapOrigin.FactoryMarkerScanBeforeFirstModification, true, DateTimeOffset.UtcNow,
            new string('0', 160), markers));

    internal static SpiNandBadBlockMap CreateCurrent(SpiNandProgramProfile profile, string deviceBinding,
        SpiNandBlockMarker[] markers) => new(new Snapshot(3, profile.ChipKey,
            profile.CatalogSha256, "EFAA21", profile.CapacityBytes, (int)profile.PageBytes,
            profile.Protocol.PagesPerBlock, deviceBinding, "", SpiNandBadBlockMapOrigin.CurrentSpareMarkerScan,
            false, DateTimeOffset.UtcNow, new string('0', 160), markers));

    public void Save(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        JsonSerializer.Serialize(destination, snapshot, JsonOptions);
    }

    public static SpiNandBadBlockMap Load(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var limited = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = source.Read(buffer)) != 0)
        {
            if (limited.Length + count > 1 << 20) throw new InvalidDataException("The NAND bad-block map exceeds 1 MiB.");
            limited.Write(buffer, 0, count);
        }
        return new SpiNandBadBlockMap(JsonSerializer.Deserialize<Snapshot>(limited.ToArray(), JsonOptions)
            ?? throw new InvalidDataException("The NAND bad-block map is empty."));
    }

    internal void ValidateBinding(SpiNandProgramProfile profile, string deviceBinding, string targetLabel)
    {
        if (ChipKey != profile.ChipKey || CatalogSha256 != profile.CatalogSha256 ||
            DeviceBinding != deviceBinding || TargetLabel != targetLabel)
            throw new InvalidOperationException("The NAND bad-block map does not match this catalog, programmer binding and physical target label.");
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
}

public enum SpiNandOperationKind { EraseAndProgramMain, EraseBlocks }

/// <summary>Explicit, single-use destructive intent. Every selected block must be good in the bound map.</summary>
public sealed class SpiNandOperationPlan
{
    private int started;
    private SpiNandOperationPlan(SpiNandProgramProfile profile, SpiNandBadBlockMap map, string deviceBinding,
        string targetLabel, long address, long length, SpiNandOperationKind kind, string? imageSha256, bool confirmed)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(map);
        if (!confirmed) throw new InvalidOperationException("The exact destructive NAND operation and block range must be confirmed.");
        profile.ReadProfile.ValidateRange(address, length);
        if (address % profile.BlockBytes != 0 || length % profile.BlockBytes != 0)
            throw new ArgumentOutOfRangeException(nameof(address), "NAND erase/program plans require whole 128-KiB blocks; OOB input is forbidden.");
        map.ValidateBinding(profile, deviceBinding, targetLabel);
        int first = (int)(address / profile.BlockBytes), blocks = (int)(length / profile.BlockBytes);
        if (map.Markers.Skip(first).Take(blocks).Any(marker => marker.IsBad))
            throw new InvalidOperationException("The NAND operation includes a factory-bad or untrusted block; no block skipping or remapping is performed.");
        if (kind == SpiNandOperationKind.EraseAndProgramMain &&
            (imageSha256 is null || imageSha256.Length != 64 || !imageSha256.All(Uri.IsHexDigit)))
            throw new ArgumentException("The program plan requires the SHA-256 of the complete frozen main-area input.", nameof(imageSha256));
        Profile = profile; BadBlockMap = map; DeviceBinding = deviceBinding; TargetLabel = targetLabel;
        Address = address; Length = length; Kind = kind; ImageSha256 = imageSha256?.ToUpperInvariant();
    }

    public SpiNandProgramProfile Profile { get; }
    public SpiNandBadBlockMap BadBlockMap { get; }
    public string DeviceBinding { get; }
    public string TargetLabel { get; }
    public long Address { get; }
    public long Length { get; }
    public SpiNandOperationKind Kind { get; }
    public string? ImageSha256 { get; }

    public static SpiNandOperationPlan CreateProgram(SpiNandProgramProfile profile, SpiNandBadBlockMap map,
        string deviceBinding, string targetLabel, long address, long length, string imageSha256, bool eraseAndProgramConfirmed)
        => new(profile, map, deviceBinding, targetLabel, address, length,
            SpiNandOperationKind.EraseAndProgramMain, imageSha256, eraseAndProgramConfirmed);

    public static SpiNandOperationPlan CreateErase(SpiNandProgramProfile profile, SpiNandBadBlockMap map,
        string deviceBinding, string targetLabel, long address, long length, bool eraseConfirmed)
        => new(profile, map, deviceBinding, targetLabel, address, length, SpiNandOperationKind.EraseBlocks, null, eraseConfirmed);

    internal void Begin(SpiNandOperationKind expectedKind, string deviceBinding, string targetLabel)
    {
        if (Kind != expectedKind) throw new InvalidOperationException("The NAND plan has a different operation type.");
        BadBlockMap.ValidateBinding(Profile, deviceBinding, targetLabel);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("The NAND operation plan was already executed; it cannot retry a possibly programmed page.");
    }
}

public sealed record SpiNandOperationResult(long VerifiedBytes, long ErasedBlocks, long ProgrammedPages);
public sealed record SpiNandModificationState(long Address, long PossiblyChangedBytes, long VerifiedBytes, long OperationAddress);

public sealed class SpiNandProgrammingException(string message, SpiNandModificationState state, byte? status, Exception inner)
    : IOException(message, inner)
{
    public SpiNandModificationState State { get; } = state;
    public byte? Status { get; } = status;
}

public sealed class SpiNandProgrammingCanceledException(string message, SpiNandModificationState state, Exception inner, CancellationToken token)
    : OperationCanceledException(message, inner, token)
{
    public SpiNandModificationState State { get; } = state;
}

public static class SpiNandProgrammer
{
    public static async Task<SpiNandBadBlockMap> CaptureBadBlockMapAsync(SpiNandProgramProfile profile,
        string deviceBinding, string targetLabel, bool factoryMarkersIntactConfirmed,
        IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!factoryMarkersIntactConfirmed || string.IsNullOrWhiteSpace(deviceBinding) || string.IsNullOrWhiteSpace(targetLabel))
            throw new InvalidOperationException("Factory-marker capture requires an identified physical target and explicit confirmation that no prior erase/program has destroyed its factory markers.");
        var bus = new NandBus(profile, spi);
        await bus.CheckTargetAsync(requireUnprotected: false, token).ConfigureAwait(false);
        var markers = new SpiNandBlockMarker[profile.Protocol.BlockCount];
        for (int block = 0; block < markers.Length; block++)
        {
            long page = (long)block * profile.Protocol.PagesPerBlock;
            byte status = await bus.LoadPageAsync(page, token).ConfigureAwait(false);
            byte[] main = await bus.ReadCacheAsync(0, 1, token).ConfigureAwait(false);
            byte[] spare = await bus.ReadCacheAsync((int)profile.PageBytes, 2, token).ConfigureAwait(false);
            markers[block] = new SpiNandBlockMarker(block, main[0], spare[0], spare[1], (byte)(status & 0x30));
            progress?.Report(block + 1);
        }
        await bus.CheckTargetAsync(requireUnprotected: false, token).ConfigureAwait(false);
        return SpiNandBadBlockMap.Create(profile, deviceBinding, targetLabel, markers);
    }

    public static async Task<SpiNandOperationResult> ProgramAsync(SpiNandOperationPlan plan, Stream frozenImage,
        long imageOffset, string deviceBinding, string targetLabel, IProgrammerSpiDebugger spi,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(frozenImage);
        if (!frozenImage.CanRead || !frozenImage.CanSeek || imageOffset < 0 || imageOffset > frozenImage.Length ||
            plan.Length > frozenImage.Length - imageOffset)
            throw new ArgumentException("The NAND image must contain the complete planned main-area range.", nameof(frozenImage));
        token.ThrowIfCancellationRequested();
        // Own an immutable snapshot before touching hardware; the plan's digest is what the operator confirmed.
        using var snapshot = new FileStream(Path.Combine(Path.GetTempPath(), "nand-image-" + Guid.NewGuid().ToString("N")),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        frozenImage.Position = imageOffset;
        var buffer = new byte[65536];
        long remaining = plan.Length;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (remaining > 0)
        {
            int count = (int)Math.Min(buffer.Length, remaining);
            await frozenImage.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            await snapshot.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            remaining -= count;
        }
        if (Convert.ToHexString(hash.GetHashAndReset()) != plan.ImageSha256)
            throw new InvalidDataException("The frozen NAND image does not match the explicitly confirmed plan digest.");
        snapshot.Position = 0;
        return await ExecuteAsync(plan, snapshot, deviceBinding, targetLabel, spi, progress, token).ConfigureAwait(false);
    }

    public static Task<SpiNandOperationResult> EraseAsync(SpiNandOperationPlan plan, string deviceBinding,
        string targetLabel, IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default)
        => ExecuteAsync(plan, null, deviceBinding, targetLabel, spi, progress, token);

    public static Task<SpiNandReadResult> VerifyMainAsync(SpiNandReadProfile profile, long address, long length,
        Stream frozenExpected, long imageOffset, IProgrammerSpiDebugger spi, IProgress<long>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(frozenExpected);
        if (!frozenExpected.CanRead || !frozenExpected.CanSeek || imageOffset < 0 || imageOffset > frozenExpected.Length ||
            length <= 0 || length > frozenExpected.Length - imageOffset)
            throw new ArgumentException("The NAND verify input must contain the complete expected main-area range.", nameof(frozenExpected));
        frozenExpected.Position = imageOffset;
        return SpiNandReader.ReadMainAsync(profile, address, length,
            new CheckingDestination(frozenExpected, address), spi, progress, token);
    }

    public static Task<SpiNandReadResult> BlankCheckMainAsync(SpiNandReadProfile profile, long address, long length,
        IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default)
        => SpiNandReader.ReadMainAsync(profile, address, length, new CheckingDestination(null, address), spi, progress, token);

    private static async Task<SpiNandOperationResult> ExecuteAsync(SpiNandOperationPlan plan, Stream? image,
        string deviceBinding, string targetLabel, IProgrammerSpiDebugger spi, IProgress<long>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        token.ThrowIfCancellationRequested();
        var bus = new NandBus(plan.Profile, spi);
        plan.Begin(image is null ? SpiNandOperationKind.EraseBlocks : SpiNandOperationKind.EraseAndProgramMain, deviceBinding, targetLabel);
        SpiNandProgramProfile profile = plan.Profile;
        long changed = 0, verified = 0, erasedBlocks = 0, programmedPages = 0, current = plan.Address;
        try
        {
            await bus.CheckTargetAsync(requireUnprotected: true, token).ConfigureAwait(false);
            // Main[0] can contain user data; use the bound map and current spare markers to qualify blocks.
            for (long address = plan.Address; address < plan.Address + plan.Length; address += profile.BlockBytes)
            {
                byte status = await bus.LoadPageAsync(address / profile.PageBytes, token).ConfigureAwait(false);
                bus.RequireCleanEcc(status);
                byte[] spareMarker = await bus.ReadCacheAsync((int)profile.PageBytes, 2, token).ConfigureAwait(false);
                if (spareMarker[0] != 0xFF || spareMarker[1] != 0xFF)
                    throw new IOException($"NAND block at 0x{address:X8} now has a bad-block spare marker; no destructive command was sent.");
            }
            for (long blockAddress = plan.Address; blockAddress < plan.Address + plan.Length; blockAddress += profile.BlockBytes)
            {
                current = blockAddress;
                await bus.CheckProtectionAsync(token).ConfigureAwait(false);
                await bus.WriteEnableAsync(token).ConfigureAwait(false);
                changed = blockAddress - plan.Address + profile.BlockBytes;
                await bus.WriteAsync(Row(profile.Protocol.EraseOpcode, blockAddress / profile.PageBytes), token).ConfigureAwait(false);
                byte status = await bus.WaitReadyAsync(profile.Protocol.EraseTimeoutMs, token).ConfigureAwait(false);
                bus.RequireCompleted(status, profile.Protocol.EraseFailMask, "erase");
                for (int page = 0; page < profile.Protocol.PagesPerBlock; page++)
                {
                    long pageAddress = blockAddress + page * profile.PageBytes;
                    byte[] blank = await bus.ReadPageAsync(pageAddress / profile.PageBytes, token).ConfigureAwait(false);
                    if (blank.Any(value => value != 0xFF))
                        throw new IOException($"NAND erase verification failed at page 0x{pageAddress / profile.PageBytes:X}.");
                }
                erasedBlocks++;
                if (image is null)
                {
                    verified += profile.BlockBytes;
                    progress?.Report(verified);
                    continue;
                }
                var data = new byte[(int)profile.PageBytes];
                for (int page = 0; page < profile.Protocol.PagesPerBlock; page++)
                {
                    current = blockAddress + page * profile.PageBytes;
                    await image.ReadExactlyAsync(data, token).ConfigureAwait(false);
                    await bus.CheckProtectionAsync(token).ConfigureAwait(false);
                    await bus.WriteEnableAsync(token).ConfigureAwait(false);
                    byte[] load = new byte[data.Length + 3];
                    load[0] = profile.Protocol.ProgramLoadOpcode;
                    data.CopyTo(load, 3); // Column 0000; exactly 2048 main bytes, never OOB or random-load.
                    await bus.WriteAsync(load, token).ConfigureAwait(false);
                    await bus.RequireWelAsync(token).ConfigureAwait(false);
                    await bus.WriteAsync(Row(profile.Protocol.ProgramExecuteOpcode, current / profile.PageBytes), token).ConfigureAwait(false);
                    status = await bus.WaitReadyAsync(profile.Protocol.ProgramTimeoutMs, token).ConfigureAwait(false);
                    bus.RequireCompleted(status, profile.Protocol.ProgramFailMask, "program");
                    byte[] actual = await bus.ReadPageAsync(current / profile.PageBytes, token).ConfigureAwait(false);
                    if (!data.AsSpan().SequenceEqual(actual))
                        throw new IOException($"NAND program verification failed at page 0x{current / profile.PageBytes:X}; the page will not be retried.");
                    programmedPages++;
                    verified += profile.PageBytes;
                    progress?.Report(verified);
                }
            }
            token.ThrowIfCancellationRequested();
            return new SpiNandOperationResult(verified, erasedBlocks, programmedPages);
        }
        catch (OperationCanceledException error)
        {
            throw new SpiNandProgrammingCanceledException($"NAND {plan.Kind} cancelled after verifying {verified:N0} bytes; up to {changed:N0} bytes may have changed.",
                new(plan.Address, changed, verified, current), error, token);
        }
        catch (Exception error)
        {
            throw new SpiNandProgrammingException($"NAND {plan.Kind} failed at 0x{current:X8}; {verified:N0} bytes verified, up to {changed:N0} bytes may have changed: {error.Message}",
                new(plan.Address, changed, verified, current), bus.LastStatus, error);
        }
        finally
        {
            // Write Disable is non-destructive; do not let cleanup replace the operation's original outcome.
            try { await bus.WriteAsync([profile.Protocol.WriteDisableOpcode], CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
        }
    }

    private static byte[] Row(byte opcode, long page) => [opcode, (byte)(page >> 16), (byte)(page >> 8), (byte)page];

    private sealed class NandBus(SpiNandProgramProfile profile, IProgrammerSpiDebugger spi)
    {
        public byte? LastStatus { get; private set; }

        public async Task CheckTargetAsync(bool requireUnprotected, CancellationToken token)
        {
            byte[] id = await ReadAsync([0x9F, 0x00], 3, token).ConfigureAwait(false);
            if (!SpiNandReadProfile.MatchesSupportedId(id)) throw new IOException("NAND target ID is not exact EFAA21.");
            await WaitReadyAsync(profile.ReadProfile.Protocol.PageReadTimeoutMs, token).ConfigureAwait(false);
            await CheckConfigurationAsync(token).ConfigureAwait(false);
            byte[] lut = await ReadAsync([profile.Protocol.LutReadOpcode, 0x00], 80, token).ConfigureAwait(false);
            if (lut.Any(value => value != 0)) throw new NotSupportedException("NAND BBM LUT is nonempty or unsupported; logical-to-physical remapping is not performed.");
            if (requireUnprotected) await CheckProtectionAsync(token).ConfigureAwait(false);
        }

        public async Task CheckProtectionAsync(CancellationToken token)
        {
            await CheckConfigurationAsync(token).ConfigureAwait(false);
            byte protection = (await ReadAsync([0x0F, profile.Protocol.ProtectionRegister], 1, token).ConfigureAwait(false))[0];
            if ((protection & 0xFB) != profile.Protocol.ProtectionValue)
                throw new InvalidOperationException($"NAND protection register A0 is 0x{protection:X2}; BP, SRP and WP-E must be clear (TB is preserved). Use the explicit protection operation to change BP.");
        }

        private async Task CheckConfigurationAsync(CancellationToken token)
        {
            byte configuration = (await ReadAsync([0x0F, 0xB0], 1, token).ConfigureAwait(false))[0];
            if (configuration != 0x18) throw new NotSupportedException($"NAND B0 is 0x{configuration:X2}; normal main-array buffer mode with ECC (18) is required.");
        }

        public async Task WriteEnableAsync(CancellationToken token)
        {
            await WaitReadyAsync(profile.ReadProfile.Protocol.PageReadTimeoutMs, token).ConfigureAwait(false);
            await WriteAsync([profile.Protocol.WriteEnableOpcode], token).ConfigureAwait(false);
            await RequireWelAsync(token).ConfigureAwait(false);
        }

        public async Task RequireWelAsync(CancellationToken token)
        {
            byte status = (await ReadAsync([0x0F, 0xC0], 1, token).ConfigureAwait(false))[0];
            LastStatus = status;
            if ((status & 0x03) != 0x02) throw new IOException($"NAND WEL is not set or BUSY is set (C0={status:X2}).");
        }

        public void RequireCompleted(byte status, byte failMask, string operation)
        {
            if ((status & (failMask | 0x03)) != 0)
                throw new IOException($"NAND {operation} failed or did not clear BUSY/WEL (C0={status:X2}).");
        }

        public void RequireCleanEcc(byte status)
        {
            if ((status & 0x30) != 0) throw new IOException($"NAND page is not ECC-clean (C0={status:X2}); verification stops.");
        }

        public async Task<byte> LoadPageAsync(long page, CancellationToken token)
        {
            await WriteAsync(Row(0x13, page), token).ConfigureAwait(false);
            return await WaitReadyAsync(profile.ReadProfile.Protocol.PageReadTimeoutMs, token).ConfigureAwait(false);
        }

        public async Task<byte[]> ReadPageAsync(long page, CancellationToken token)
        {
            RequireCleanEcc(await LoadPageAsync(page, token).ConfigureAwait(false));
            return await ReadCacheAsync(0, (int)profile.PageBytes, token).ConfigureAwait(false);
        }

        public async Task<byte> WaitReadyAsync(int timeoutMs, CancellationToken token)
        {
            var timer = Stopwatch.StartNew();
            while (true)
            {
                byte status = (await ReadAsync([0x0F, 0xC0], 1, token).ConfigureAwait(false))[0];
                LastStatus = status;
                if ((status & 1) == 0) return status;
                if (timer.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException($"NAND BUSY did not clear within {timeoutMs} ms.");
                await Task.Delay(1, token).ConfigureAwait(false);
            }
        }

        public Task<byte[]> ReadCacheAsync(int column, int count, CancellationToken token)
            => ReadAsync([0x03, (byte)(column >> 8), (byte)column, 0], count, token);
        public Task<byte[]> ReadAsync(byte[] prefix, int count, CancellationToken token)
            => TransferAsync(SpiTransferKind.CommandRead, prefix, count, token);
        public async Task WriteAsync(byte[] command, CancellationToken token)
            => _ = await TransferAsync(SpiTransferKind.Write, command, 0, token).ConfigureAwait(false);

        private async Task<byte[]> TransferAsync(SpiTransferKind kind, byte[] output, int count, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(spi);
            token.ThrowIfCancellationRequested();
            if (!spi.CanDebugSpi) throw new InvalidOperationException("The active programmer does not expose SPI transfers.");
            if (output.Length + count > 4096) throw new InvalidOperationException("NAND transaction exceeds 4096 bytes.");
            byte[] response = await spi.ExecuteSpiTransferAsync(kind, output, count,
                new SpiDebugSettings(Clock: profile.ReadProfile.ClockIndex), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (response is null || response.Length != count) throw new IOException("NAND SPI response length is incorrect.");
            return response;
        }
    }

    private sealed class CheckingDestination(Stream? expected, long address) : Stream
    {
        private long compared;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> actual, CancellationToken token = default)
        {
            byte[] wanted = new byte[actual.Length];
            if (expected is null) Array.Fill(wanted, (byte)0xFF);
            else await expected.ReadExactlyAsync(wanted, token).ConfigureAwait(false);
            for (int i = 0; i < wanted.Length; i++)
                if (wanted[i] != actual.Span[i]) throw new IOException($"NAND {(expected is null ? "blank check" : "verification")} mismatch at 0x{address + compared + i:X8}: expected {wanted[i]:X2}, actual {actual.Span[i]:X2}.");
            compared += actual.Length;
        }
    }
}
