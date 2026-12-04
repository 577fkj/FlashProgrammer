namespace FlashProgrammer.Core.Programmers;

public sealed record NorRangeCheckDifference(long Address, byte Expected, byte Actual);

public sealed record NorRangeCheckResult(long RequestedBytes, long BytesChecked, long DifferenceCount,
    long? FirstDifferenceAddress, byte? Expected, byte? Actual)
{
    public const int DetailLimit = 256;

    /// <summary>At most <see cref="DetailLimit"/> immutable mismatch records, in address order.</summary>
    public IReadOnlyList<NorRangeCheckDifference> Details { get; private init; } = Array.Empty<NorRangeCheckDifference>();

    /// <summary>Differences beyond <see cref="Details"/>; the count is exact for the scanned bytes.</summary>
    public long OmittedDifferenceCount => Math.Max(0, DifferenceCount - Details.Count);

    public bool IsComplete => BytesChecked == RequestedBytes;

    internal NorRangeCheckResult(long requestedBytes, long bytesChecked, long differenceCount,
        long? firstDifferenceAddress, byte? expected, byte? actual,
        IReadOnlyList<NorRangeCheckDifference> details)
        : this(requestedBytes, bytesChecked, differenceCount, firstDifferenceAddress, expected, actual)
    {
        Details = Array.AsReadOnly(details.ToArray());
    }
}

public sealed class NorRangeCheckException : IOException
{
    public NorRangeCheckException(string message, NorRangeCheckResult partialResult, Exception innerException)
        : base(message, innerException)
    {
        PartialResult = partialResult;
    }

    public NorRangeCheckResult PartialResult { get; }
}

/// <summary>Read-only comparison against a frozen document range or the NOR erased value.</summary>
public static class NorRangeCheck
{
    public const int DetailLimit = NorRangeCheckResult.DetailLimit;

    public static Task<NorRangeCheckResult> VerifyAsync(NorReadPlan plan, Stream expected, long expectedOffset,
        Func<uint, int, CancellationToken, Task<byte[]>> readChunk, IProgress<long>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(readChunk);
        token.ThrowIfCancellationRequested();
        if (!expected.CanRead || !expected.CanSeek)
            throw new ArgumentException("The expected image must be a readable, seekable stream.", nameof(expected));
        if (expectedOffset < 0 || expectedOffset > expected.Length || plan.Length > expected.Length - expectedOffset)
            throw new ArgumentOutOfRangeException(nameof(expectedOffset), "The expected image range does not contain the selected byte count.");
        return AnalyzeAsync(plan, expected, expectedOffset, null, false, readChunk, progress, token);
    }

    public static Task<NorRangeCheckResult> CheckErasedAsync(NorReadPlan plan,
        Func<uint, int, CancellationToken, Task<byte[]>> readChunk, bool stopAtFirstDifference = false,
        IProgress<long>? progress = null, CancellationToken token = default)
        => AnalyzeAsync(plan, null, 0, 0xFF, stopAtFirstDifference, readChunk, progress, token);

    private static async Task<NorRangeCheckResult> AnalyzeAsync(NorReadPlan plan, Stream? expected, long expectedOffset,
        byte? expectedFill, bool stopAtFirstDifference, Func<uint, int, CancellationToken, Task<byte[]>> readChunk,
        IProgress<long>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(readChunk);
        if (expected is null == (expectedFill is null))
            throw new ArgumentException("Specify exactly one expected stream or fill byte.");

        byte[]? expectedBytes = expected is null ? null : new byte[NorReadPlan.ChunkBytes];
        var details = new List<NorRangeCheckDifference>(NorRangeCheckResult.DetailLimit);
        long checkedLength = 0;
        long differenceCount = 0;
        long? firstDifference = null;
        byte? firstExpected = null;
        byte? firstActual = null;

        NorRangeCheckResult BuildResult() => new(plan.Length, checkedLength, differenceCount,
            firstDifference, firstExpected, firstActual, details);

        try
        {
            token.ThrowIfCancellationRequested();
            if (expected is not null)
                expected.Position = expectedOffset;

            while (checkedLength < plan.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(NorReadPlan.ChunkBytes, plan.Length - checkedLength);
                uint address = checked((uint)(plan.Address + checkedLength));
                if (expectedBytes is not null)
                    await expected!.ReadExactlyAsync(expectedBytes.AsMemory(0, count), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                byte[] actual = await readChunk(address, count, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (actual is null || actual.Length != count)
                    throw new InvalidDataException($"NOR read returned {actual?.Length ?? 0} bytes; expected {count}.");

                for (int i = 0; i < count; i++)
                {
                    byte wanted = expectedBytes is null ? expectedFill!.Value : expectedBytes[i];
                    if (actual[i] == wanted) continue;
                    differenceCount++;
                    if (details.Count < NorRangeCheckResult.DetailLimit)
                        details.Add(new(plan.Address + checkedLength + i, wanted, actual[i]));
                    if (firstDifference is not null) continue;
                    firstDifference = plan.Address + checkedLength + i;
                    firstExpected = wanted;
                    firstActual = actual[i];
                    if (stopAtFirstDifference)
                    {
                        checkedLength += i + 1;
                        progress?.Report(checkedLength);
                        token.ThrowIfCancellationRequested();
                        return BuildResult();
                    }
                }
                checkedLength += count;
                progress?.Report(checkedLength);
            }

            token.ThrowIfCancellationRequested();
            return BuildResult();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            NorRangeCheckResult partial = BuildResult();
            string lastAddress = partial.BytesChecked == 0
                ? "none (no bytes were successfully compared)"
                : $"0x{plan.Address + partial.BytesChecked - 1:X8}";
            string message = $"NOR range check failed after comparing the prefix {partial.BytesChecked:N0} of {plan.Length:N0} bytes; " +
                $"last successfully compared address: {lastAddress}. Cause: {error.Message}";
            throw new NorRangeCheckException(message, partial, error);
        }
    }
}
