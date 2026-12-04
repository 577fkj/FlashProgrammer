using System.Security.Cryptography;

namespace FlashProgrammer.Core.Programmers;

public sealed class NorAutoProgramPlan
{
    private int started;
    private NorAutoProgramPlan(NorProgramProfile profile, long address, long length, NorEraseOperation erase,
        string imageSha256, bool confirmed)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(erase);
        if (!confirmed) throw new InvalidOperationException("The exact NOR erase/program range must be explicitly confirmed.");
        profile.ValidateRange(address, length);
        if (!profile.EraseOperations.Contains(erase) || address % erase.SizeBytes != 0 || length % erase.SizeBytes != 0)
            throw new ArgumentOutOfRangeException(nameof(address), "The NOR automatic range must align exactly to an existing erase unit; it is never expanded.");
        if (profile.Chip.ReadIdOpcode != "9F" || profile.Chip.ReadIdLength != 3)
            throw new NotSupportedException("The NOR automatic path requires a configured three-byte JEDEC 9F ID.");
        if (imageSha256 is null || imageSha256.Length != 64 || !imageSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("The NOR plan requires a frozen image SHA-256.", nameof(imageSha256));
        Profile = profile; Address = address; Length = length; EraseOperation = erase; ImageSha256 = imageSha256.ToUpperInvariant();
    }
    public NorProgramProfile Profile { get; }
    public long Address { get; }
    public long Length { get; }
    public NorEraseOperation EraseOperation { get; }
    public string ImageSha256 { get; }
    public static NorAutoProgramPlan Create(NorProgramProfile profile, long address, long length,
        NorEraseOperation eraseOperation, string imageSha256, bool eraseAndProgramConfirmed)
        => new(profile, address, length, eraseOperation, imageSha256, eraseAndProgramConfirmed);
    internal void Begin()
    {
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("The NOR erase/program plan was already executed.");
    }
}

public sealed record NorAutoProgramState(long Address, long PossiblyChangedBytes, long VerifiedBytes, long OperationAddress);
public sealed class NorAutoProgrammingException(string message, NorAutoProgramState state, Exception inner) : IOException(message, inner)
{
    public NorAutoProgramState State { get; } = state;
}
public sealed class NorAutoProgrammingCanceledException(string message, NorAutoProgramState state, Exception inner, CancellationToken token)
    : OperationCanceledException(message, inner, token)
{
    public NorAutoProgramState State { get; } = state;
}

/// <summary>One exact erase/program/verify operation under the caller's exclusive device-operation lease.</summary>
public static class NorAutoProgrammer
{
    public static async Task<long> ExecuteAsync(NorAutoProgramPlan plan, Stream frozenImage, long imageOffset,
        IProgrammerSpiDebugger spi, IProgrammerNorMemoryReader memoryReader, IProgress<long>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(frozenImage);
        ArgumentNullException.ThrowIfNull(spi);
        ArgumentNullException.ThrowIfNull(memoryReader);
        token.ThrowIfCancellationRequested();
        if (!spi.CanDebugSpi || !memoryReader.CanReadNorMemory) throw new InvalidOperationException("The active programmer lacks NOR erase/program/verify capabilities.");
        if (!frozenImage.CanRead || !frozenImage.CanSeek || imageOffset < 0 || imageOffset > frozenImage.Length || plan.Length > frozenImage.Length - imageOffset)
            throw new ArgumentException("The NOR source must contain the complete planned image range.", nameof(frozenImage));
        using var snapshot = new FileStream(Path.Combine(Path.GetTempPath(), "nor-auto-" + Guid.NewGuid().ToString("N")),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        frozenImage.Position = imageOffset;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long remaining = plan.Length;
        while (remaining > 0)
        {
            int count = (int)Math.Min(buffer.Length, remaining);
            await frozenImage.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            await snapshot.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            remaining -= count;
        }
        if (Convert.ToHexString(hash.GetHashAndReset()) != plan.ImageSha256)
            throw new InvalidDataException("The NOR automatic image changed after the exact operation plan was confirmed.");
        plan.Begin();
        long changed = 0, verified = 0, current = plan.Address;
        bool eraseCompleted = false;
        try
        {
            byte[] idFrame = await spi.ExecuteSpiTransferAsync(SpiTransferKind.FullDuplex, [0x9F, 0xFF, 0xFF, 0xFF], 4,
                new SpiDebugSettings(Clock: plan.Profile.ClockIndex), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (idFrame is null || idFrame.Length != 4 || !plan.Profile.Chip.HasExactIdMatch(idFrame.AsSpan(1, 3).ToArray()))
                throw new IOException("The fresh NOR JEDEC ID does not match the exact selected catalog entry.");
            for (long offset = 0; offset < plan.Length; offset += plan.EraseOperation.SizeBytes)
            {
                current = plan.Address + offset;
                eraseCompleted = false;
                await NorProgrammer.EraseAsync(plan.Profile, current, plan.EraseOperation.SizeBytes, plan.EraseOperation,
                    spi, memoryReader, token: token).ConfigureAwait(false);
                eraseCompleted = true;
                changed = offset + plan.EraseOperation.SizeBytes;
                await NorProgrammer.ProgramAsync(plan.Profile, current, snapshot, offset, plan.EraseOperation.SizeBytes,
                    spi, memoryReader, token: token).ConfigureAwait(false);
                var readPlan = new NorReadPlan(plan.Profile.ChipKey, plan.Profile.CatalogSha256, plan.Profile.CapacityBytes,
                    current, plan.EraseOperation.SizeBytes, plan.Profile.ReadCommand, plan.Profile.ClockHz);
                NorRangeCheckResult result = await NorRangeCheck.VerifyAsync(readPlan, snapshot, offset,
                    (address, count, cancellation) => memoryReader.ReadNorMemoryAsync(plan.Profile.ReadCommand, address, count, cancellation, plan.Profile.ClockIndex),
                    token: token).ConfigureAwait(false);
                if (result.DifferenceCount != 0 || !result.IsComplete) throw new IOException($"NOR automatic final verification failed at 0x{result.FirstDifferenceAddress:X8}.");
                verified += plan.EraseOperation.SizeBytes;
                progress?.Report(verified);
            }
            token.ThrowIfCancellationRequested();
            return verified;
        }
        catch (OperationCanceledException error)
        {
            if (!eraseCompleted && error is NorProgrammingCanceledException { TargetMayHaveChanged: true })
                changed = current - plan.Address + plan.EraseOperation.SizeBytes;
            throw new NorAutoProgrammingCanceledException($"NOR automatic operation cancelled; {verified:N0} bytes verified, up to {changed:N0} bytes may have changed.",
                new(plan.Address, changed, verified, current), error, token);
        }
        catch (Exception error)
        {
            if (!eraseCompleted && error is NorProgrammingException { TargetMayHaveChanged: true })
                changed = current - plan.Address + plan.EraseOperation.SizeBytes;
            throw new NorAutoProgrammingException($"NOR automatic operation failed at 0x{current:X8}; {verified:N0} bytes verified, up to {changed:N0} bytes may have changed: {error.Message}",
                new(plan.Address, changed, verified, current), error);
        }
    }
}
