namespace FlashProgrammer.Core.Documents;

public static class FileSearch
{
    public static async Task<long> FindAsync(string path, byte[] pattern, long start = 0,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (pattern.Length is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(pattern), "查找模式须为 1～4096 字节。");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (start < 0 || start > file.Length) throw new ArgumentOutOfRangeException(nameof(start));
        file.Position = start;
        byte[] buffer = new byte[(1 << 20) + pattern.Length - 1];
        int carry = 0;
        long offset = start;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = await file.ReadAsync(buffer.AsMemory(carry, (1 << 20)), token);
            if (read == 0) return -1;
            int total = carry + read;
            int hit = buffer.AsSpan(0, total).IndexOf(pattern);
            if (hit >= 0) return checked(offset + hit);
            int nextCarry = Math.Min(pattern.Length - 1, total);
            buffer.AsSpan(total - nextCarry, nextCarry).CopyTo(buffer);
            offset = checked(offset + total - nextCarry);
            carry = nextCarry;
        }
    }
}
