namespace FlashProgrammer.Core.Documents;

public sealed record ComparisonResult(long ExpectedLength, long ActualLength, long DifferenceCount,
    long? FirstDifference, byte? Expected, byte? Actual);

public static class FileCompare
{
    public static async Task<ComparisonResult> CompareAsync(string expectedPath, string actualPath,
        CancellationToken token = default)
    {
        await using var expected = Open(expectedPath, FileShare.ReadWrite);
        await using var actual = Open(actualPath, FileShare.Read);
        byte[] a = new byte[1 << 20], b = new byte[1 << 20];
        long shared = Math.Min(expected.Length, actual.Length);
        long differences = Math.Abs(expected.Length - actual.Length);
        long? first = null;
        byte? firstExpected = null, firstActual = null;
        for (long offset = 0; offset < shared;)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(a.Length, shared - offset);
            await expected.ReadExactlyAsync(a.AsMemory(0, count), token);
            await actual.ReadExactlyAsync(b.AsMemory(0, count), token);
            if (!a.AsSpan(0, count).SequenceEqual(b.AsSpan(0, count)))
            {
                for (int i = 0; i < count; i++)
                {
                    if (a[i] == b[i]) continue;
                    differences++;
                    if (first is not null) continue;
                    first = offset + i;
                    firstExpected = a[i]; firstActual = b[i];
                }
            }
            offset += count;
        }
        if (first is null && expected.Length != actual.Length)
        {
            first = shared;
            if (expected.Length > shared) firstExpected = (byte)expected.ReadByte();
            if (actual.Length > shared) firstActual = (byte)actual.ReadByte();
        }
        return new(expected.Length, actual.Length, differences, first, firstExpected, firstActual);
    }

    private static FileStream Open(string path, FileShare share) => new(path, FileMode.Open, FileAccess.Read, share,
        1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
}
