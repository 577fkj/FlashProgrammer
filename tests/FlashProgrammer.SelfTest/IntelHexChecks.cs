using System.Text;
using System.Text.Json;
using FlashProgrammer.Core.Documents;

namespace FlashProgrammer.SelfTest;

internal static class IntelHexChecks
{
    public static async Task RunAsync()
    {
        int checks = 0;
        const string eof = ":00000001FF";
        const string simple = ":0400000001020304F2";
        void Check(bool condition, string name)
        {
            checks++;
            if (!condition) throw new Exception("Intel HEX FAIL: " + name);
        }
        async Task<(uint Address, byte[] Bytes)> ImportAsync(string text)
        {
            using var source = new MemoryStream(Encoding.Latin1.GetBytes(text));
            using var destination = new MemoryStream();
            uint address = await IntelHexFile.ImportAsync(source, destination);
            return (address, destination.ToArray());
        }
        async Task RejectAsync(string text)
        {
            try { await ImportAsync(text); }
            catch (InvalidDataException) { checks++; return; }
            throw new Exception("Intel HEX accepted invalid/unsupported input: " + text[..Math.Min(80, text.Length)]);
        }
        async Task<string> ExportAsync(byte[] bytes, uint address)
        {
            using var source = new MemoryStream(bytes);
            using var destination = new MemoryStream();
            await IntelHexFile.ExportAsync(source, destination, address);
            return Encoding.ASCII.GetString(destination.ToArray());
        }

        foreach (string newline in new[] { "\n", "\r\n", "\r" })
        {
            var parsed = await ImportAsync(simple + newline + eof);
            Check(parsed.Address == 0 && parsed.Bytes.SequenceEqual(new byte[] { 1, 2, 3, 4 }), "known checksum / newline");
        }
        var classic = await ImportAsync(":10010000214601360121470136007EFE09D2190140\n" + eof);
        Check(classic.Address == 0x100 && Convert.ToHexString(classic.Bytes) == "214601360121470136007EFE09D21901", "published-format vector");
        var lowercase = await ImportAsync((simple + "\n" + eof).ToLowerInvariant());
        Check(lowercase.Bytes.SequenceEqual(new byte[] { 1, 2, 3, 4 }), "lowercase hex");
        var emptyLines = await ImportAsync("\n" + simple + "\n\n" + eof + "\n\n");
        Check(emptyLines.Bytes.Length == 4, "empty lines");
        var linear = await ImportAsync(Record(0, 4, [0x80, 0]) + "\n" + simple + "\n" + eof);
        Check(linear.Address == 0x80000000 && linear.Bytes.Length == 4, "unsigned extended linear address");
        var segment = await ImportAsync(Record(0, 2, [0x12, 0x34]) + "\n" + Record(0x10, 0, [1, 2]) + "\n" +
            Record(0, 4, [0, 1]) + "\n" + Record(0x2352, 0, [3, 4]) + "\n" + eof);
        Check(segment.Address == 0x12350 && segment.Bytes.SequenceEqual(new byte[] { 1, 2, 3, 4 }), "segment/linear switch is contiguous");
        var top = await ImportAsync(Record(0, 4, [0xFF, 0xFF]) + "\n" + Record(0xFFFF, 0, [0x5A]) + "\n" + eof);
        Check(top.Address == uint.MaxValue && top.Bytes[0] == 0x5A, "last 32-bit address");

        foreach (string text in new[]
        {
            "", eof, simple, simple[..^2] + "F3\n" + eof,
            simple[1..] + "\n" + eof, ":0Z00000000\n" + eof,
            simple + "0\n" + eof, simple + "00\n" + eof,
            ":0300000001020304F3\n" + eof, " " + simple + "\n" + eof,
            "\xEF\xBB\xBF" + simple + "\n" + eof,
            simple + "\n" + eof + "\n" + eof, simple + "\n" + eof + "\n" + simple,
            simple + "\n" + eof + "\ntrailing", simple + "\n" + Record(0, 1, [0]),
            simple + "\n" + Record(1, 1, []),
            Record(0, 0, []) + "\n" + eof,
            Record(0, 4, [0]) + "\n" + simple + "\n" + eof,
            Record(0, 2, [0, 0, 0]) + "\n" + simple + "\n" + eof,
            Record(1, 4, [0, 0]) + "\n" + simple + "\n" + eof,
            Record(1, 2, [0, 0]) + "\n" + simple + "\n" + eof,
            Record(0, 3, [0, 0, 0, 0]) + "\n" + simple + "\n" + eof,
            Record(0, 5, [0, 0, 0, 0]) + "\n" + simple + "\n" + eof,
            Record(0, 6, []) + "\n" + simple + "\n" + eof,
            simple + "\n" + Record(5, 0, [5]) + "\n" + eof, // gap
            simple + "\n" + Record(0, 0, [1, 2, 3, 4]) + "\n" + eof, // identical overlap
            simple + "\n" + Record(3, 0, [0xFF]) + "\n" + eof, // conflicting overlap
            Record(4, 0, [5]) + "\n" + simple + "\n" + eof, // out of order
            Record(0xFFFF, 0, [1, 2]) + "\n" + eof,
            Record(0, 4, [0xFF, 0xFF]) + "\n" + Record(0xFFFF, 0, [1, 2]) + "\n" + eof,
            ":" + new string('0', 522) + "\n" + eof,
            simple.Replace('F', 'é') + "\n" + eof
        }) await RejectAsync(text);

        // Maximum-sized records cross the 4 KiB reader buffer, without whole-file input allocation in the parser.
        byte[] block = Enumerable.Range(0, 255).Select(i => (byte)i).ToArray();
        string maximumRecords = string.Join('\n', Enumerable.Range(0, 20).Select(i => Record((ushort)(i * 255), 0, block))) + "\n" + eof;
        var maximum = await ImportAsync(maximumRecords);
        Check(maximum.Bytes.SequenceEqual(Enumerable.Range(0, 20).SelectMany(_ => block)), "255-byte records / reader boundary");

        Check(await ExportAsync([1, 2, 3, 4], 0) == ":020000040000FA\r\n" + simple + "\r\n" + eof + "\r\n", "independent expected export/checksums");
        byte[] image = Enumerable.Range(0, 100_000).Select(i => (byte)(i * 7)).ToArray();
        foreach (uint address in new uint[] { 0, 0xFFF0, 0x8000FFF0 })
        {
            string text = await ExportAsync(image, address);
            var roundtrip = await ImportAsync(text);
            Check(roundtrip.Address == address && roundtrip.Bytes.SequenceEqual(image), "multi-bank roundtrip");
            Check(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).All(l => l.TrimEnd('\r').Length <= 75), "bounded export records");
        }
        var topRoundtrip = await ImportAsync(await ExportAsync([0xA5], uint.MaxValue));
        Check(topRoundtrip.Address == uint.MaxValue && topRoundtrip.Bytes[0] == 0xA5, "export final address without wrap");
        await ExpectAsync<ArgumentOutOfRangeException>(() => ExportAsync([], 0));
        await ExpectAsync<ArgumentOutOfRangeException>(() => ExportAsync([1, 2], uint.MaxValue));
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            using var input = new MemoryStream([1]);
            using var output = new MemoryStream();
            await ExpectAsync<OperationCanceledException>(() => IntelHexFile.ImportAsync(input, output, cancelled.Token));
            await ExpectAsync<OperationCanceledException>(() => IntelHexFile.ExportAsync(input, output, 0, cancelled.Token));
            Check(output.Length == 0, "cancelled conversion writes nothing");
        }
        using (var same = new MemoryStream())
        {
            await ExpectAsync<ArgumentException>(() => IntelHexFile.ImportAsync(same, same));
            await ExpectAsync<ArgumentException>(() => IntelHexFile.ExportAsync(same, same));
        }

        string directory = Path.Combine(Path.GetTempPath(), "ch347tools-hex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string original = Path.Combine(directory, "input.IHEX");
            string originalText = Record(0, 4, [0x80, 0]) + "\n" + simple + "\n" + eof;
            await File.WriteAllTextAsync(original, originalText, new UTF8Encoding(false));
            using var document = await BufferDocument.OpenAsync(original);
            Check(document.BaseAddress == 0x80000000 && document.Length == 4 && !document.IsDirty, "HEX document state");
            using (var metadata = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(document.WorkPath)!, "session.json"))))
                Check(metadata.RootElement.GetProperty("hexBaseAddress").GetUInt32() == document.BaseAddress, "recovery base address");
            document.WorkingStream.WriteByte(0xA5);
            document.MarkDirty();
            string saved = Path.Combine(directory, "saved.hex");
            await document.SaveAsync(saved);
            var edited = await ImportAsync(await File.ReadAllTextAsync(saved));
            Check(edited.Address == document.BaseAddress && edited.Bytes.SequenceEqual(new byte[] { 0xA5, 2, 3, 4 }), "document exports edited bytes with base");
            Check(await File.ReadAllTextAsync(original) == originalText, "imported source unchanged");
            Check(!document.IsDirty && document.SavedPath == saved, "successful HEX save state");
            document.WorkingStream.Position = 1;
            document.WorkingStream.WriteByte(0x5A);
            document.MarkDirty();
            byte[] before = await File.ReadAllBytesAsync(saved);
            using (var locked = new FileStream(saved, FileMode.Open, FileAccess.Read, FileShare.Read))
                await ExpectAsync<IOException>(() => document.SaveAsync(saved));
            Check(document.IsDirty && (await File.ReadAllBytesAsync(saved)).SequenceEqual(before), "failed HEX replace retains dirty work / destination");
            Check(!Directory.GetFiles(directory, "*.tmp").Any(), "failed HEX save cleans temporary");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await ExpectAsync<OperationCanceledException>(() => document.SaveAsync(saved, cancelled.Token));
                Check(document.IsDirty && (await File.ReadAllBytesAsync(saved)).SequenceEqual(before), "cancelled HEX save preserves state");
                await ExpectAsync<OperationCanceledException>(() => BufferDocument.OpenAsync(original, cancelled.Token));
            }
            string binary = Path.Combine(directory, "saved.bin");
            await document.SaveAsync(binary);
            Check((await File.ReadAllBytesAsync(binary)).SequenceEqual(new byte[] { 0xA5, 0x5A, 3, 4 }), "BIN output is raw");
            Check(document.BaseAddress == 0x80000000, "live document retains mapping after BIN save");
            using (var reopened = await BufferDocument.OpenAsync(binary))
                Check(reopened.BaseAddress == 0, "BIN does not embed a base address");
            await document.SaveAsync(original);
            var replaced = await ImportAsync(await File.ReadAllTextAsync(original));
            Check(replaced.Address == document.BaseAddress && replaced.Bytes[1] == 0x5A, "atomic save back to HEX source");
            await File.WriteAllTextAsync(original, simple + "\n" + eof + "\n" + simple);
            string invalidBefore = await File.ReadAllTextAsync(original);
            await ExpectAsync<InvalidDataException>(() => BufferDocument.OpenAsync(original));
            Check(await File.ReadAllTextAsync(original) == invalidBefore, "failed import preserves source");
            using (var raw = await BufferDocument.CreateAsync(3, 0xFF))
            {
                await raw.SaveAsync(Path.Combine(directory, "new.HEX"));
                var rawExport = await ImportAsync(await File.ReadAllTextAsync(raw.SavedPath!));
                Check(rawExport.Address == 0 && rawExport.Bytes.SequenceEqual(new byte[] { 0xFF, 0xFF, 0xFF }), "raw/new document exports HEX at zero");
            }
        }
        finally { Directory.Delete(directory, true); }
        Console.WriteLine($"Intel HEX checks passed ({checks} assertions/rejections; contiguous images, atomic saves, no hardware access).");
    }

    private static string Record(ushort address, byte type, byte[] data)
    {
        int sum = data.Length + (address >> 8) + (address & 0xFF) + type + data.Sum(b => (int)b);
        return $":{data.Length:X2}{address:X4}{type:X2}{Convert.ToHexString(data)}{unchecked((byte)-sum):X2}";
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Intel HEX expected " + typeof(T).Name);
    }
}
