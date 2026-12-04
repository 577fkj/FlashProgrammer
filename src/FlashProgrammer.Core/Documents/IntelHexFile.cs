using System.Buffers.Binary;
using System.Text;

namespace FlashProgrammer.Core.Documents;

/// <summary>Streaming Intel HEX conversion. Streams remain owned by the caller.</summary>
public static class IntelHexFile
{
    public static bool HasExtension(string path) =>
        Path.GetExtension(path).Equals(".hex", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".ihex", StringComparison.OrdinalIgnoreCase);

    /// <summary>Writes a contiguous image; returns the absolute address of its first byte.</summary>
    public static async Task<uint> ImportAsync(Stream source, Stream destination,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (!source.CanRead || !destination.CanWrite || ReferenceEquals(source, destination))
            throw new ArgumentException("需要不同的可读输入流和可写输出流。");
        token.ThrowIfCancellationRequested();
        // ponytail: accept only ordered, contiguous data; add a sparse range model before accepting holes.
        // Latin1 maps bytes exactly; non-ASCII, BOMs and whitespace cannot be hidden by decoding.
        using var reader = new StreamReader(source, Encoding.Latin1, false, 4096, leaveOpen: true);
        char[] chunk = new char[4096];
        var line = new StringBuilder(521);
        long lineNumber = 1, end = 0;
        uint addressBase = 0;
        uint? first = null;
        bool eof = false, afterCr = false;

        InvalidDataException Invalid(string message) => new($"Intel HEX 第 {lineNumber} 行：{message}");

        async Task ProcessLineAsync()
        {
            token.ThrowIfCancellationRequested();
            if (line.Length == 0) return;
            if (eof) throw Invalid("EOF 后仍有记录。");
            if (line.Length < 11 || line[0] != ':' || line.Length % 2 != 1)
                throw Invalid("记录格式或长度无效。");
            byte[] record;
            try { record = Convert.FromHexString(line.ToString().AsSpan(1)); }
            catch (FormatException) { throw Invalid("记录必须仅包含 ASCII 十六进制字符。"); }
            int count = record[0];
            if (record.Length != count + 5) throw Invalid("字节计数与记录长度不符。");
            if ((record.Sum(b => (int)b) & 0xFF) != 0) throw Invalid("校验和不符。");
            int offset = BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(1, 2));
            byte type = record[3];
            if (type != 0 && offset != 0) throw Invalid("控制记录的地址必须为 0000。");
            switch (type)
            {
                case 0:
                    if (offset + count > 0x10000) throw Invalid("数据记录跨越 64 KiB 地址边界。");
                    long start = (long)addressBase + offset;
                    if (start + count > 0x1_0000_0000L) throw Invalid("地址超出 32 位范围。");
                    if (count == 0) break;
                    if (first.HasValue && start != end)
                        throw Invalid("仅支持递增的连续地址；拒绝稀疏洞、重叠和乱序记录，不自动填充。");
                    first ??= (uint)start;
                    await destination.WriteAsync(record.AsMemory(4, count), token);
                    end = start + count;
                    break;
                case 1:
                    if (count != 0) throw Invalid("EOF 必须为零长度。");
                    eof = true;
                    break;
                case 2:
                case 4:
                    if (count != 2) throw Invalid("扩展地址必须为两个字节。");
                    addressBase = (uint)BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(4, 2))
                        << (type == 2 ? 4 : 16);
                    break;
                case 3:
                case 5:
                    throw Invalid("当前不支持入口地址记录（03/05）；不会静默丢弃入口元数据。");
                default:
                    throw Invalid($"不支持记录类型 {type:X2}。");
            }
        }

        int read;
        while ((read = await reader.ReadAsync(chunk.AsMemory(), token)) != 0)
        {
            for (int i = 0; i < read; i++)
            {
                char c = chunk[i];
                if (c == '\n' && afterCr) { afterCr = false; continue; }
                afterCr = c == '\r';
                if (c is '\r' or '\n')
                {
                    await ProcessLineAsync();
                    line.Clear();
                    lineNumber++;
                }
                else
                {
                    if (line.Length == 521) throw Invalid("记录超过 255 个数据字节的长度上限。");
                    line.Append(c);
                }
            }
        }
        if (line.Length != 0) await ProcessLineAsync();
        if (!eof) throw Invalid("缺少 EOF 记录。");
        if (!first.HasValue) throw Invalid("镜像没有数据字节。");
        return first.Value;
    }

    /// <summary>Exports the entire seekable image using type 04 addresses and 32-byte data records.</summary>
    public static async Task ExportAsync(Stream source, Stream destination, uint baseAddress = 0,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (!source.CanRead || !source.CanSeek || !destination.CanWrite || ReferenceEquals(source, destination))
            throw new ArgumentException("需要可定位的输入流和不同的可写输出流。");
        token.ThrowIfCancellationRequested();
        long length = source.Length;
        if (length <= 0 || length > 0x1_0000_0000L - baseAddress)
            throw new ArgumentOutOfRangeException(nameof(source), "Intel HEX 镜像不能为空或超出 32 位地址范围。");
        source.Position = 0;
        using var writer = new StreamWriter(destination, new UTF8Encoding(false), 4096, leaveOpen: true)
        { NewLine = "\r\n" };
        byte[] data = new byte[32];
        long address = baseAddress, remaining = length;
        long previousUpper = -1;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            long upper = address >> 16;
            if (upper != previousUpper)
            {
                byte[] extended = [(byte)(upper >> 8), (byte)upper];
                await writer.WriteLineAsync(FormatRecord(0, 4, extended).AsMemory(), token);
                previousUpper = upper;
            }
            int offset = (int)(address & 0xFFFF);
            int count = (int)Math.Min(Math.Min(data.Length, remaining), 0x10000 - offset);
            await source.ReadExactlyAsync(data.AsMemory(0, count), token);
            await writer.WriteLineAsync(FormatRecord((ushort)offset, 0, data.AsSpan(0, count)).AsMemory(), token);
            address += count;
            remaining -= count;
        }
        await writer.WriteLineAsync(":00000001FF".AsMemory(), token);
        await writer.FlushAsync(token);
    }

    private static string FormatRecord(ushort address, byte type, ReadOnlySpan<byte> data)
    {
        byte[] record = new byte[data.Length + 5];
        record[0] = (byte)data.Length;
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(1, 2), address);
        record[3] = type;
        data.CopyTo(record.AsSpan(4));
        record[^1] = unchecked((byte)-record.Sum(b => (int)b));
        return ":" + Convert.ToHexString(record);
    }
}
