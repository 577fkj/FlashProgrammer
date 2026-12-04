using System.Security.Cryptography;

namespace FlashProgrammer.Core.Programmers;

public sealed class SpiNandLogicalOperationPlan
{
    private readonly SpiNandBadBlockMap map;
    private readonly string binding, target;
    private int started;
    private SpiNandLogicalOperationPlan(SpiNandProgramProfile profile, SpiNandBadBlockMap map,
        string deviceBinding, string targetLabel, long address, long length, string? imageSha256,
        SpiNandOperationKind kind, bool confirmed)
    {
        if (!confirmed) throw new InvalidOperationException("Confirm the exact NAND logical operation, fixed mapping and range.");
        Mapping = SpiNandLogicalReadPlan.Create(profile, map, deviceBinding, targetLabel, address, length);
        if (address % profile.BlockBytes != 0 || length % profile.BlockBytes != 0)
            throw new ArgumentOutOfRangeException(nameof(address), "Logical NAND erase/program requires whole 128-KiB logical blocks.");
        if (kind == SpiNandOperationKind.EraseAndProgramMain &&
            (imageSha256 is null || imageSha256.Length != 64 || !imageSha256.All(Uri.IsHexDigit)))
            throw new ArgumentException("A logical program plan requires the complete frozen image SHA-256.", nameof(imageSha256));
        this.map = map; binding = deviceBinding; target = targetLabel;
        ImageSha256 = imageSha256?.ToUpperInvariant(); Kind = kind;
    }
    public SpiNandLogicalReadPlan Mapping { get; }
    public SpiNandOperationKind Kind { get; }
    public string? ImageSha256 { get; }
    public static SpiNandLogicalOperationPlan CreateProgram(SpiNandProgramProfile profile, SpiNandBadBlockMap map,
        string deviceBinding, string targetLabel, long address, long length, string imageSha256, bool confirmed)
        => new(profile, map, deviceBinding, targetLabel, address, length, imageSha256, SpiNandOperationKind.EraseAndProgramMain, confirmed);
    public static SpiNandLogicalOperationPlan CreateErase(SpiNandProgramProfile profile, SpiNandBadBlockMap map,
        string deviceBinding, string targetLabel, long address, long length, bool confirmed)
        => new(profile, map, deviceBinding, targetLabel, address, length, null, SpiNandOperationKind.EraseBlocks, confirmed);
    internal void Begin(SpiNandOperationKind kind, string deviceBinding, string targetLabel)
    {
        if (Kind != kind || binding != deviceBinding || target != targetLabel)
            throw new InvalidOperationException("The logical NAND plan does not match this operation and physical-target binding.");
        map.ValidateBinding(Mapping.Profile, deviceBinding, targetLabel);
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("The logical NAND plan was already executed and cannot be retried.");
    }
    internal SpiNandOperationPlan PhysicalPlan(SpiNandLogicalSegment segment, string? digest)
        => Kind == SpiNandOperationKind.EraseBlocks
            ? SpiNandOperationPlan.CreateErase(Mapping.Profile, map, binding, target, segment.DeviceAddress, segment.Length, true)
            : SpiNandOperationPlan.CreateProgram(Mapping.Profile, map, binding, target, segment.DeviceAddress, segment.Length, digest!, true);
}

public sealed record SpiNandPhysicalRange(long Address, long Length);
public sealed record SpiNandLogicalModificationState(long LogicalAddress, long VerifiedBytes,
    IReadOnlyList<SpiNandPhysicalRange> PossiblyChangedRanges, long OperationLogicalAddress);
public sealed class SpiNandLogicalProgrammingException(string message, SpiNandLogicalModificationState state, Exception inner)
    : IOException(message, inner)
{
    public SpiNandLogicalModificationState State { get; } = state;
}
public sealed class SpiNandLogicalProgrammingCanceledException(string message, SpiNandLogicalModificationState state,
    Exception inner, CancellationToken token) : OperationCanceledException(message, inner, token)
{
    public SpiNandLogicalModificationState State { get; } = state;
}

/// <summary>Whole-block logical operations use one fixed saved BBT; physical protocol remains in SpiNandProgrammer.</summary>
public static class SpiNandLogicalProgrammer
{
    public static async Task<SpiNandOperationResult> ProgramAsync(SpiNandLogicalOperationPlan plan, Stream frozenImage,
        long imageOffset, string deviceBinding, string targetLabel, IProgrammerSpiDebugger spi,
        IProgress<long>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan); ArgumentNullException.ThrowIfNull(frozenImage);
        if (plan.Kind != SpiNandOperationKind.EraseAndProgramMain || !frozenImage.CanRead || !frozenImage.CanSeek ||
            imageOffset < 0 || imageOffset > frozenImage.Length || plan.Mapping.Length > frozenImage.Length - imageOffset)
            throw new ArgumentException("The frozen image must contain the complete logical program range.", nameof(frozenImage));
        using var snapshot = new FileStream(Path.Combine(Path.GetTempPath(), "nand-logical-" + Guid.NewGuid().ToString("N")),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        frozenImage.Position = imageOffset;
        byte[] buffer = new byte[65536];
        for (long remaining = plan.Mapping.Length; remaining > 0;)
        {
            int count = (int)Math.Min(buffer.Length, remaining);
            await frozenImage.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            await snapshot.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            remaining -= count;
        }
        if (Convert.ToHexString(hash.GetHashAndReset()) != plan.ImageSha256)
            throw new InvalidDataException("The logical NAND image differs from the confirmed SHA-256; no erase was sent.");
        snapshot.Position = 0;
        return await ExecuteAsync(plan, snapshot, deviceBinding, targetLabel, spi, progress, token).ConfigureAwait(false);
    }
    public static Task<SpiNandOperationResult> EraseAsync(SpiNandLogicalOperationPlan plan, string deviceBinding,
        string targetLabel, IProgrammerSpiDebugger spi, IProgress<long>? progress = null, CancellationToken token = default)
        => ExecuteAsync(plan, null, deviceBinding, targetLabel, spi, progress, token);

    private static async Task<SpiNandOperationResult> ExecuteAsync(SpiNandLogicalOperationPlan plan, Stream? snapshot,
        string deviceBinding, string targetLabel, IProgrammerSpiDebugger spi, IProgress<long>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan); ArgumentNullException.ThrowIfNull(spi);
        token.ThrowIfCancellationRequested();
        plan.Begin(snapshot is null ? SpiNandOperationKind.EraseBlocks : SpiNandOperationKind.EraseAndProgramMain, deviceBinding, targetLabel);
        long verified = 0, erased = 0, programmed = 0, current = plan.Mapping.Address;
        var changed = new List<SpiNandPhysicalRange>();
        try
        {
            foreach (SpiNandLogicalSegment segment in plan.Mapping.Segments)
            {
                current = segment.LogicalAddress;
                token.ThrowIfCancellationRequested();
                long baseVerified = verified;
                IProgress<long>? blockProgress = progress is null ? null : new ForwardProgress(value => progress.Report(baseVerified + value));
                SpiNandOperationResult result;
                try
                {
                    if (snapshot is null)
                        result = await SpiNandProgrammer.EraseAsync(plan.PhysicalPlan(segment, null), deviceBinding, targetLabel,
                            spi, blockProgress, token).ConfigureAwait(false);
                    else
                    {
                        byte[] block = new byte[(int)segment.Length];
                        await snapshot.ReadExactlyAsync(block, token).ConfigureAwait(false);
                        using var image = new MemoryStream(block, writable: false);
                        string digest = Convert.ToHexString(SHA256.HashData(block));
                        result = await SpiNandProgrammer.ProgramAsync(plan.PhysicalPlan(segment, digest), image, 0,
                            deviceBinding, targetLabel, spi, blockProgress, token).ConfigureAwait(false);
                    }
                }
                catch (SpiNandProgrammingException error)
                {
                    AddPartial(segment, error.State);
                    throw;
                }
                catch (SpiNandProgrammingCanceledException error)
                {
                    AddPartial(segment, error.State);
                    throw;
                }
                changed.Add(new(segment.DeviceAddress, segment.Length));
                verified += result.VerifiedBytes; erased += result.ErasedBlocks; programmed += result.ProgrammedPages;
            }
            token.ThrowIfCancellationRequested();
            return new(verified, erased, programmed);
        }
        catch (Exception error)
        {
            var state = new SpiNandLogicalModificationState(plan.Mapping.Address, verified, changed.AsReadOnly(), current);
            string message = $"Logical NAND {plan.Kind} stopped at 0x{current:X}; {verified:N0} logical bytes verified, {changed.Count} fixed device ranges may have changed: {error.Message}";
            if (error is OperationCanceledException)
                throw new SpiNandLogicalProgrammingCanceledException(message, state, error, token);
            throw new SpiNandLogicalProgrammingException(message, state, error);
        }
        void AddPartial(SpiNandLogicalSegment segment, SpiNandModificationState state)
        {
            if (state.PossiblyChangedBytes > 0) changed.Add(new(segment.DeviceAddress, state.PossiblyChangedBytes));
            verified += state.VerifiedBytes;
            current = segment.LogicalAddress + state.OperationAddress - segment.DeviceAddress;
        }
    }
    private sealed class ForwardProgress(Action<long> report) : IProgress<long> { public void Report(long value) => report(value); }
}
